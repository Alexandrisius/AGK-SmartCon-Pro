using System.Text.Json;
using Autodesk.Revit.DB;
using SmartCon.Core.Compatibility;
using SmartCon.Core.Logging;
using SmartCon.Core.Models.Agent;
using SmartCon.Core.Services.Interfaces;
using SmartCon.Revit.Agent.Tools.Families;

namespace SmartCon.Revit.Agent.Tools.Read;

/// <summary>
/// Reads the parameters of a family document with type scope: definition
/// metadata (instance/type, shared GUID, storage, formula, lookup tables,
/// canSetValue/canSetFormula) and values per family type. The batch form
/// (<c>familyIds</c>, up to 50) reads several families in one call - the
/// benchmark kept losing rounds to one-by-one calls over family lists.
/// </summary>
public sealed class GetFamilyParametersTool : AgentReadToolBase
{
    private const int DefaultLimit = 100;
    private const int MaxLimit = 500;
    private const int DefaultMaxValues = 20;
    private const int MaxValues = 100;
    private const int MaxNestedFamiliesReported = 50;
    private const int LargeResultHintChars = 20000;

    /// <summary>
    /// Batch size the compact rows aim at: the orchestrator result budget for
    /// THIS tool minus room for the envelope and the message. The migration run
    /// (v18 wave 6) raised the get_family_parameters budget to the family-matrix
    /// value, so the self-check must count against the SAME number — a fixed
    /// 40k target compacted a 41-family batch down to 5 parameters per family
    /// while the envelope budget still had room.
    /// </summary>
    private static int BatchTargetCharacters =>
        ToolResultBudget.MaxCharactersFor("get_family_parameters") - 800;

    private const int MinShownParameters = 5;

    public GetFamilyParametersTool(IRevitContext revitContext) : base(revitContext)
    {
    }

    public override AgentToolDefinition Definition { get; } = new()
    {
        Name = "get_family_parameters",
        Description =
            "Lists family parameters with their scope (instance/type), id (FamilyParameter.Id), " +
            "shared GUID, isBuiltIn (built-in parameters cannot be removed), storage type, " +
            "formula, lookup tables, canSetValue/canSetFormula and the value of each family type. " +
            "parametersTotalInFamily is the count BEFORE nameContains/scope filters; matchedCount is " +
            "the number of parameters that matched the filters and total is its paging total " +
            "(matchedCount=0 means the filter found nothing; the family was still read). " +
            "parameters[] is flat: address a row with " +
            "parameters.byId[id] or parameters.byName[name], a type value with " +
            "valuesByType.byName[typeName]. " +
            "familyIds (array, up to 50) reads several families in ONE call and returns " +
            "families[] with the same per-family payload (nameContains/scope/limits apply " +
            "to every family); a batch that exceeds the context budget keeps EVERY family " +
            "as compact rows (name, guid, storage, instance flag, counts; compact=true) " +
            "instead of dropping families - formulas and values then need the single-family " +
            "form. compact=true asks for those compact rows explicitly. " +
            "parameterNamePrefix filters every family's parameter list to names with that " +
            "prefix (case-insensitive) — the cheap one-call ФОП audit ('which family " +
            "documents actually embed the definitions') without paging unfiltered " +
            "parameters. " +
            "isShared/nestedFamilies[] report the family's own shared flag and its nested " +
            "subfamilies with theirs: a SHARED nested family is scheduled as a separate row " +
            "and its parameters must be shared too, while a geometric nesting needs nothing " +
            "(nestedCount/sharedNestedCount are the audit numbers). " +
            "Opens the family document in the background; the Family Editor is never shown.",
        Risk = AgentToolRisk.Read,
        SupportsDryRun = false,
        InputSchemaJson = @"{""type"":""object"",""properties"":{" + DocumentIdPropertyJson + @"""familyId"":{""type"":""integer""},""familyIds"":{""type"":""array"",""items"":{""type"":""integer""},""minItems"":1,""maxItems"":50,""description"":""Batch: read several families in one call; each entry gets the same payload as the single-family form. In a batch includeValues defaults to FALSE (metadata only — values are the timeout hot spot); pass includeValues=true explicitly to read per-type values""},""familyNames"":{""type"":""array"",""items"":{""type"":""string""},""minItems"":1,""maxItems"":50,""description"":""Batch by family names instead of ids (same batch semantics as familyIds); unmatched names are listed in unknownFamilyNames""},""compact"":{""type"":""boolean"",""default"":false,""description"":""Return compact parameter rows (name, guid, storage, instance flag, counts) without formulas/values — the ФОП-audit shape a large batch falls back to anyway""},""parameterNamePrefix"":{""type"":""string"",""description"":""Keep only parameters whose name starts with this prefix (case-insensitive) — e.g. a vendor or ФОП prefix; turns a 50-family batch into a one-call audit of which family documents embed these definitions""},""sharedOnly"":{""type"":""boolean"",""default"":false,""description"":""Keep only SHARED parameters (общие, with GUIDs) — the migration-audit shape: one batch call returns the whole family x shared-parameter matrix without family/built-in noise""},""minParametersPerFamily"":{""type"":""integer"",""minimum"":1,""maximum"":50,""description"":""Raises the compact-degradation floor: the per-family row trim stops at N parameters instead of the budget floor (the batch may then exceed the compact budget - the envelope trimmer guards the rest); combine with parameterNamePrefix for a full one-call audit""},""familyUniqueId"":{""type"":""string""},""familyName"":{""type"":""string""},""nameContains"":{""type"":""string""},""scope"":{""type"":""string"",""enum"":[""all"",""instance"",""type""],""default"":""all""},""includeValues"":{""type"":""boolean"",""description"":""Per-type values: true for a single family (default), false for a batch (default) — one parameter's values: get_family_parameter_values""},""maxValuesPerParameter"":{""type"":""integer"",""default"":20,""maximum"":100},""limit"":{""type"":""integer"",""default"":100,""maximum"":500},""offset"":{""type"":""integer"",""default"":0}},""additionalProperties"":false}"
    };

    protected override ToolResult Execute(Document doc, JsonElement args, CancellationToken ct)
    {
        // Batch reads open family documents: dismiss and report modal dialogs
        // instead of hanging on a click (live v17, P0 1.1).
        using var dialogs = AgentFamilyDialogSuppressor.BeginSafe(Context);
        var batchIds = TryGetIntArray(args, "familyIds");
        IReadOnlyList<string>? unknownFamilyNames = null;
        if (batchIds is not { Count: > 0 })
        {
            // The name selector mirrors the job selects and list_family_types:
            // before ids are known the model addresses families by name (live
            // feedback v17 — the gap cost an extra list_families round).
            var batchNames = TryGetStringArray(args, "familyNames");
            if (batchNames is { Count: > 0 })
            {
                var resolvedIds = new List<long>();
                var unknown = new List<string>();
                foreach (var name in batchNames)
                {
                    ct.ThrowIfCancellationRequested();
                    var resolved = AgentFamilyReader.ResolveFamily(doc, null, name, null, out _, out _);
                    if (resolved is not null)
                        resolvedIds.Add(resolved.Id.GetValue());
                    else
                        unknown.Add(name);
                }

                batchIds = resolvedIds;
                unknownFamilyNames = unknown;
            }
        }

        if (batchIds is { Count: > 0 })
            return ExecuteBatch(doc, args, batchIds, dialogs, ct, unknownFamilyNames);

        if (unknownFamilyNames is { Count: > 0 })
        {
            // Every requested name missed: an honest empty batch beats a generic
            // single-family "family not found".
            var emptyPayload = new Dictionary<string, object?>
            {
                ["families"] = Array.Empty<object>(),
                ["familyCount"] = 0,
                ["okCount"] = 0,
                ["failedCount"] = 0,
                ["unknownFamilyNames"] = unknownFamilyNames
            };
            AttachSuppressedDialogs(emptyPayload, dialogs);
            return ToolResult.Ok(
                AgentJson.Serialize(emptyPayload),
                "None of the " + unknownFamilyNames.Count + " family name(s) matched a loaded family: " +
                string.Join(", ", unknownFamilyNames) + ". [Action: check the spelling with list_families]");
        }

        var family = AgentFamilyReader.ResolveFamily(
            doc,
            TryGetLong(args, "familyId"),
            AgentJson.GetString(args, "familyName"),
            AgentJson.GetString(args, "familyUniqueId"),
            out var errorCode,
            out var message);
        if (family is null)
            return ToolResult.Fail(errorCode ?? "family_not_found", message ?? "Family not found.");

        var (payload, familyMessage, failure) = ReadFamily(
            doc, args, family, AgentJson.GetBool(args, "includeValues", true), ct);
        if (payload is null)
            return ToolResult.Fail(
                failure ?? "family_open_failed", familyMessage);

        AttachSuppressedDialogs(payload, dialogs);

        if (AgentJson.GetBool(args, "compact", false))
        {
            // CompactBatch builds short rows only for payloads marked ok
            // (the batch path sets it while collecting); without the flag the
            // single-family compact reply was the FULL payload with a
            // "compact":true envelope (validator v16, P1-2).
            payload["ok"] = true;
            return CompactBatch(
                new List<object?> { payload }, 1, 1, 0,
                "Family '" + family.Name + "'",
                AgentJson.GetInt(args, "minParametersPerFamily", 0),
                requestedCompact: true);
        }

        var json = AgentJson.Serialize(payload);

        // One gentle nudge when the single-family result is large: the model
        // that keeps calling this per family should switch to the batch form.
        if (json.GetRawText().Length > LargeResultHintChars
            && familyMessage.IndexOf("familyIds", StringComparison.Ordinal) < 0)
        {
            familyMessage += " NOTE: reading several families? Pass familyIds (up to 50) " +
                             "to read them all in one call.";
        }

        return ToolResult.Ok(json, familyMessage);
    }

    private ToolResult ExecuteBatch(
        Document doc,
        JsonElement args,
        IReadOnlyList<long> familyIds,
        AgentFamilyDialogSuppressor? dialogs,
        CancellationToken ct,
        IReadOnlyList<string>? unknownFamilyNames = null)
    {
        var families = new List<object?>(familyIds.Count);
        var okCount = 0;
        // Batch reads default to metadata-only: values per type dominate the
        // runtime (a 4-family batch with values blew the 30 s tool timeout twice
        // in the ФОП session; 20 families without values took 6.4 s). An explicit
        // includeValues=true still reads them.
        var batchIncludeValues = AgentJson.GetBool(args, "includeValues", false);
        foreach (var id in familyIds)
        {
            ct.ThrowIfCancellationRequested();

            var startedAt = DateTime.UtcNow;
            var family = AgentFamilyReader.ResolveFamily(
                doc, id, null, null, out var errorCode, out var message);
            if (family is null)
            {
                families.Add(new Dictionary<string, object?>
                {
                    ["familyId"] = id,
                    ["ok"] = false,
                    ["error"] = errorCode ?? "family_not_found",
                    ["message"] = message ?? "Family not found."
                });
                continue;
            }

            var (payload, familyMessage, failure) = ReadFamily(doc, args, family, batchIncludeValues, ct);
            if (payload is null)
            {
                families.Add(new Dictionary<string, object?>
                {
                    ["familyId"] = id,
                    ["ok"] = false,
                    ["error"] = failure ?? "family_open_failed",
                    ["message"] = familyMessage,
                    ["elapsedMs"] = (int)(DateTime.UtcNow - startedAt).TotalMilliseconds
                });
                continue;
            }

            payload["ok"] = true;
            payload["elapsedMs"] = (int)(DateTime.UtcNow - startedAt).TotalMilliseconds;
            families.Add(payload);
            okCount++;
        }

        var failedCount = familyIds.Count - okCount;
        var batchPayload = new Dictionary<string, object?>
        {
            ["families"] = families,
            ["familyCount"] = familyIds.Count,
            ["okCount"] = okCount,
            ["failedCount"] = failedCount,
            ["unknownFamilyNames"] = unknownFamilyNames is { Count: > 0 } ? unknownFamilyNames : null,
            ["includeValues"] = batchIncludeValues
        };
        AttachSuppressedDialogs(batchPayload, dialogs);

        var baseMessage = "Read " + okCount + " of " + familyIds.Count + " family(ies)" +
                          (failedCount > 0 ? ", " + failedCount + " not found" : string.Empty) +
                          (unknownFamilyNames is { Count: > 0 }
                              ? ", " + unknownFamilyNames.Count + " name(s) not matched: " +
                                string.Join(", ", unknownFamilyNames)
                              : string.Empty) +
                          (batchIncludeValues
                              ? string.Empty
                              : " (values off by default in a batch — pass includeValues=true " +
                                "to read per-type values, or use get_family_parameter_values " +
                                "for one parameter)");

        // Live case 2 round 4: a 20-family batch exceeded the context budget and
        // the generic trimmer halved the families array - the model re-read the
        // same ids. When the full batch does not fit, every family is kept as a
        // COMPACT row (parameter name, guid, storage, instance flag, counts);
        // formulas and values stay one single-family call away.
        var requestedCompact = AgentJson.GetBool(args, "compact", false);
        if (!requestedCompact
            && AgentJson.Serialize(batchPayload).GetRawText().Length <= BatchTargetCharacters)
        {
            return ToolResult.Ok(
                AgentJson.Serialize(batchPayload), baseMessage + ".");
        }

        return CompactBatch(
            families, familyIds.Count, okCount, failedCount, baseMessage,
            AgentJson.GetInt(args, "minParametersPerFamily", 0),
            requestedCompact);
    }

    private static void AttachSuppressedDialogs(
        Dictionary<string, object?> payload,
        AgentFamilyDialogSuppressor? dialogs)
    {
        if (dialogs?.Suppressed.Count is not > 0)
            return;

        payload["suppressedDialogs"] = dialogs.Suppressed
            .Select(dialog => new Dictionary<string, object?>
            {
                ["dialogId"] = dialog.DialogId,
                ["message"] = dialog.Message,
                ["answer"] = dialog.Answer
            })
            .ToList();
    }

    /// <summary>
    /// Формирует компактное представление пакета семейств. Отмечает degradedToCompact=true
    /// только если компактный режим был навязан бюджетом контекста или параметры семейств были усечены.
    /// </summary>
    private ToolResult CompactBatch(
        List<object?> families,
        int familyCount,
        int okCount,
        int failedCount,
        string baseMessage,
        int minParametersPerFamily,
        bool requestedCompact)
    {
        // Wave 11 (live run 6): the budget floor kept every family at a handful
        // of rows; the model re-read families one by one to see the full set.
        var shownFloor = Math.Max(MinShownParameters, Math.Min(50, minParametersPerFamily));
        var shown = int.MaxValue;
        List<object?> compactRows;
        Dictionary<string, object?> payload;
        while (true)
        {
            compactRows = BuildCompactRows(families, shown);
            var truncatedInPass = compactRows
                .OfType<Dictionary<string, object?>>()
                .Any(row => row.GetValueOrDefault("parametersTruncated") is true);
            var degradedInPass = !requestedCompact || truncatedInPass;
            payload = new Dictionary<string, object?>
            {
                ["compact"] = true,
                // Флаг деградации ставим честно: только если компактность навязана бюджетом или часть параметров усечена.
                ["degradedToCompact"] = degradedInPass,
                ["families"] = compactRows,
                ["familyCount"] = familyCount,
                ["okCount"] = okCount,
                ["failedCount"] = failedCount,
                ["hint"] = degradedInPass
                    ? "COMPACT degradation (the batch exceeded the context budget). Rows keep " +
                      "parameter name, guid, storage, spec, group, instance flag, type count — " +
                      "and the formula string on every formula-driven row (isDeterminedByFormula:" +
                      "true), so the formula audit survives the degradation. For per-type values " +
                      "call get_family_parameters with a single familyId."
                    : "Compact rows keep parameter name, guid, storage, spec, group, instance flag, " +
                      "type count and formula strings. For per-type values call get_family_parameters " +
                      "with a single familyId."
            };
            if (AgentJson.Serialize(payload).GetRawText().Length <= BatchTargetCharacters
                || shown <= shownFloor)
            {
                break;
            }

            shown = Math.Max(shownFloor, shown / 2);
        }

        var stillLarge = AgentJson.Serialize(payload).GetRawText().Length > BatchTargetCharacters;
        var shownCount = CountShownParameters(payload);
        var truncatedAny = compactRows
            .OfType<Dictionary<string, object?>>()
            .Any(row => row.GetValueOrDefault("parametersTruncated") is true);
        var degraded = !requestedCompact || truncatedAny;
        var prefix = degraded
            ? "COMPACT DEGRADATION: the batch exceeded the context budget, so every family " +
              "is a compact row (formulas ride along on formula-driven rows; per-type values do not). "
            : "Compact view (formulas ride along on formula-driven rows; per-type values do not). ";
        var messageText = prefix + baseMessage + ": parameter name, " +
                          "guid, storage, instance flag" +
                          (shownCount.HasValue
                              ? ", " + shownCount.Value + " parameter(s) per family shown"
                              : string.Empty) +
                          "; formulas and values via a single-family call (familyId)" +
                          (truncatedAny
                              ? "; parametersTruncated families - re-run the same batch with " +
                                "parameterNamePrefix (e.g. a vendor prefix) to audit that slice in full"
                              : string.Empty) +
                          (stillLarge
                              ? "; the batch is still too large for the context - split " +
                                "familyIds into several calls"
                              : string.Empty) + ".";
        return ToolResult.Ok(AgentJson.Serialize(payload), messageText);
    }

    private static List<object?> BuildCompactRows(List<object?> families, int shown)
    {
        var rows = new List<object?>(families.Count);
        foreach (var family in families)
        {
            if (family is not Dictionary<string, object?> payload
                || payload.GetValueOrDefault("ok") is not true)
            {
                rows.Add(family);
                continue;
            }

            var reports = payload.GetValueOrDefault("parameters")
                as List<FamilyParameterReport> ?? new List<FamilyParameterReport>();
            var row = new Dictionary<string, object?>
            {
                ["familyId"] = payload.GetValueOrDefault("familyId"),
                ["familyName"] = payload.GetValueOrDefault("familyName"),
                ["ok"] = true,
                ["typeCount"] = payload.GetValueOrDefault("typeCount"),
                ["isShared"] = payload.GetValueOrDefault("isShared"),
                ["nestedCount"] = payload.GetValueOrDefault("nestedCount"),
                ["sharedNestedCount"] = payload.GetValueOrDefault("sharedNestedCount"),
                ["parametersTotalInFamily"] = payload.GetValueOrDefault("parametersTotalInFamily"),
                ["matchedCount"] = payload.GetValueOrDefault("matchedCount"),
                ["nameContains"] = payload.GetValueOrDefault("nameContains"),
                ["total"] = payload.GetValueOrDefault("total"),
                ["parameters"] = reports
                    .Take(shown)
                    .Select(parameter =>
                    {
                        var row = new Dictionary<string, object?>
                        {
                            ["name"] = parameter.Name,
                            ["guid"] = parameter.Guid,
                            ["storageType"] = parameter.StorageType,
                            // spec/group decide whether a ФОП definition is
                            // compatible BEFORE any write (live v17, 2.2).
                            ["spec"] = parameter.Spec,
                            ["group"] = parameter.Group,
                            ["isInstance"] = parameter.IsInstance,
                            // The formula audit must survive the compact
                            // degradation: the formula string rides along on
                            // formula-driven rows only (name + formula cover the
                            // migration matrix without per-type values). The key
                            // itself is absent on plain rows — a null-valued key
                            // tripped the compact-contract parity test.
                            ["isDeterminedByFormula"] = parameter.IsDeterminedByFormula
                        };
                        if (parameter.IsBuiltIn)
                        {
                            // Помечаем встроенные параметры Revit даже в compact-режиме,
                            // чтобы не путать их с пользовательскими необщими параметрами семейства.
                            row["isBuiltIn"] = true;
                        }

                        if (parameter.IsDeterminedByFormula
                            && !string.IsNullOrEmpty(parameter.Formula))
                        {
                            row["formula"] = parameter.Formula!.Length <= 160
                                ? parameter.Formula
                                : parameter.Formula.Substring(0, 160) + "…";
                        }

                        return row;
                    })
                    .ToList()
            };
            if (reports.Count > shown)
            {
                row["parametersShown"] = Math.Min(shown, reports.Count);
                row["parametersTruncated"] = true;
            }

            rows.Add(row);
        }

        return rows;
    }

    private static int? CountShownParameters(Dictionary<string, object?> payload)
    {
        if (payload.GetValueOrDefault("families") is not List<object?> rows || rows.Count == 0)
            return null;

        foreach (var row in rows)
        {
            if (row is Dictionary<string, object?> family
                && family.GetValueOrDefault("ok") is true
                && family.TryGetValue("parametersShown", out _))
            {
                return family.GetValueOrDefault("parametersShown") as int?;
            }
        }

        return null;
    }

    private (Dictionary<string, object?>? Payload, string Message, string? ErrorCode) ReadFamily(
        Document doc,
        JsonElement args,
        Autodesk.Revit.DB.Family family,
        bool includeValues,
        CancellationToken ct)
    {
        var scopeText = AgentJson.GetString(args, "scope");
        bool? wantInstance = null;
        if (!string.IsNullOrWhiteSpace(scopeText)
            && !string.Equals(scopeText, "all", StringComparison.OrdinalIgnoreCase))
        {
            wantInstance = AgentFamilyReader.ParseScope(scopeText, out var scopeMessage);
            if (wantInstance is null)
                return (null, scopeMessage ?? "scope must be all, instance or type.",
                    "invalid_arguments");
        }

        var nameContains = AgentJson.GetString(args, "nameContains");
        // Prefix filter: the one-call ФОП audit shape (v16 C1) — keeps only
        // parameters whose name starts with the prefix, so a 50-family batch
        // answers "which documents embed these definitions" without unfiltered
        // parameter dumps.
        var namePrefix = AgentJson.GetString(args, "parameterNamePrefix")?.Trim();
        // Фильтр sharedOnly: оставляем только общие (GUID-несущие) параметры семейства.
        var sharedOnly = AgentJson.GetBool(args, "sharedOnly", false);
        var maxValues = AgentPaging.NormalizeLimit(
            AgentJson.GetInt(args, "maxValuesPerParameter", DefaultMaxValues),
            DefaultMaxValues,
            MaxValues);
        var offset = AgentPaging.NormalizeOffset(AgentJson.GetInt(args, "offset", 0));
        var limit = AgentPaging.NormalizeLimit(
            AgentJson.GetInt(args, "limit", DefaultLimit),
            DefaultLimit,
            MaxLimit);

        // ФОП session: one family took 21.4 s with no visible reason; the timers
        // below make the open/report split visible in smartcon.log (Debug level).
        Document? familyDoc = null;
        string? openErrorCode = null;
        string? openMessage = null;
        bool opened;
        using (SmartConLogger.Measure("FamilyDocOpen"))
        {
            opened = AgentFamilyReader.TryOpenFamilyDocument(
                doc,
                family,
                out familyDoc,
                out openErrorCode,
                out openMessage);
        }

        if (!opened)
        {
            return (null,
                openMessage ?? "The family document could not be opened.",
                openErrorCode ?? "family_open_failed");
        }

        try
        {
            var manager = familyDoc!.FamilyManager;
            var types = AgentFamilyReader.GetTypes(manager);

            // Shared nested families are scheduled as separate rows and need
            // shared parameters of their own; geometric nesting needs nothing.
            // Collected from the already-open family document (v14 pilot).
            var nestedRows = new List<object>();
            var nestedTotal = 0;
            var sharedNestedCount = 0;
            var nestedTruncated = false;
            foreach (var element in new FilteredElementCollector(familyDoc)
                         .OfClass(typeof(Autodesk.Revit.DB.Family)))
            {
                if (element is not Autodesk.Revit.DB.Family nestedFamily || nestedFamily.IsOwnerFamily)
                    continue;

                nestedTotal++;
                var isShared = nestedFamily.get_Parameter(BuiltInParameter.FAMILY_SHARED)
                    ?.AsInteger() == 1;
                if (isShared)
                    sharedNestedCount++;
                if (nestedRows.Count < MaxNestedFamiliesReported)
                    nestedRows.Add(new { name = nestedFamily.Name, isShared });
                else
                    nestedTruncated = true;
            }

            var ownerIsShared = familyDoc.OwnerFamily
                .get_Parameter(BuiltInParameter.FAMILY_SHARED)?.AsInteger() == 1;

            var filtered = new List<FamilyParameter>();
            foreach (var parameter in manager.GetParameters())
            {
                ct.ThrowIfCancellationRequested();

                if (wantInstance.HasValue && parameter.IsInstance != wantInstance.Value)
                    continue;

                if (sharedOnly && (!parameter.IsShared || parameter.GUID == Guid.Empty))
                    continue;

                if (!string.IsNullOrWhiteSpace(nameContains)
                    && !AgentFamilySpecs.ContainsNormalized(
                        parameter.Definition.Name,
                        nameContains!))
                {
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(namePrefix)
                    && !SmartCon.Core.Services.Agent.AgentFamilyText.NormalizeForMatch(parameter.Definition.Name)
                        .StartsWith(
                            SmartCon.Core.Services.Agent.AgentFamilyText.NormalizeForMatch(namePrefix!),
                            StringComparison.Ordinal))
                {
                    continue;
                }

                filtered.Add(parameter);
            }

            var page = AgentPaging.Slice(filtered, offset, limit);
            var reports = new List<FamilyParameterReport>(page.Count);
            using (var reportTimer = SmartConLogger.Measure("FamilyParameterReports"))
            {
                foreach (var parameter in page)
                {
                    ct.ThrowIfCancellationRequested();
                    reports.Add(AgentFamilyReader.BuildParameterReport(
                        parameter,
                        types,
                        includeValues,
                        maxValues,
                        familyDoc));
                }
            }

            var nextOffset = offset + reports.Count;
            var typeNames = new List<string>();
            for (var index = 0; index < types.Count && index < 100; index++)
                typeNames.Add(types[index].Name);

            var payload = new Dictionary<string, object?>
            {
                ["familyId"] = family.Id.GetValue(),
                ["familyName"] = family.Name,
                ["category"] = family.FamilyCategory?.Name,
                ["isShared"] = ownerIsShared,
                ["nestedCount"] = nestedTotal,
                ["sharedNestedCount"] = sharedNestedCount,
                ["nestedFamilies"] = nestedRows,
                ["nestedFamiliesTruncated"] = nestedTruncated ? true : null,
                // Total in the family BEFORE nameContains/scope filters: "total" below
                // is the paging total of the filtered set and used to read as "the
                // family only has this many parameters" (external harness feedback).
                ["parametersTotalInFamily"] = manager.GetParameters().Count,
                ["matchedCount"] = filtered.Count,
                ["nameContains"] = string.IsNullOrWhiteSpace(nameContains) ? null : nameContains,
                ["parameterNamePrefix"] = string.IsNullOrWhiteSpace(namePrefix) ? null : namePrefix,
                ["sharedOnly"] = sharedOnly ? true : null,
                ["typeCount"] = types.Count,
                ["types"] = typeNames,
                ["typesTruncated"] = types.Count > typeNames.Count,
                ["currentType"] = manager.CurrentType?.Name,
                ["parameters"] = reports,
                ["total"] = filtered.Count,
                ["returned"] = reports.Count,
                ["offset"] = offset,
                ["nextOffset"] = nextOffset < filtered.Count ? nextOffset : (int?)null,
                ["truncated"] = nextOffset < filtered.Count,
                ["maxValuesPerParameter"] = maxValues
            };

            var message = "Family '" + family.Name + "': " + reports.Count + " of " +
                          filtered.Count + " matched parameter(s) of " +
                          manager.GetParameters().Count + " in the family, " + types.Count +
                          " type(s)" +
                          (nextOffset < filtered.Count ? ", next offset " + nextOffset : string.Empty) +
                          (nestedTotal > 0
                              ? "; " + nestedTotal + " nested famil(ies), " + sharedNestedCount +
                                " SHARED (scheduled separately)"
                              : string.Empty) +
                          (types.Count == 0 ? ". The family has no types (empty family)." : ".");
            return (payload, message, null);
        }
        finally
        {
            CloseQuietly(familyDoc);
        }
    }

    private static void CloseQuietly(Document? familyDoc)
    {
        // FamilyManager batch pattern (#96 / REVIT-237190): close + COM release +
        // render-thread nudge.
        AgentFamilyDocCloser.Close(familyDoc);
    }

    private static bool Has(JsonElement args, string name)
    {
        if (args.ValueKind != JsonValueKind.Object)
            return false;

        if (args.TryGetProperty(name, out _))
            return true;

        foreach (var property in args.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    private static long? TryGetLong(JsonElement args, string property)
    {
        if (args.ValueKind != JsonValueKind.Object
            || !args.TryGetProperty(property, out var value)
            || value.ValueKind != JsonValueKind.Number
            || !value.TryGetInt64(out var result))
        {
            return null;
        }

        return result;
    }

    private static IReadOnlyList<long>? TryGetIntArray(JsonElement args, string property)
    {
        if (args.ValueKind != JsonValueKind.Object
            || !args.TryGetProperty(property, out var value)
            || value.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var ids = new List<long>();
        foreach (var item in value.EnumerateArray())
        {
            // Non-integer entries never reach the tool in production (schema
            // validation); a malformed direct call falls back to the single path.
            if (item.ValueKind != JsonValueKind.Number || !item.TryGetInt64(out var id))
                return null;
            ids.Add(id);
        }

        return ids;
    }

    private static IReadOnlyList<string>? TryGetStringArray(JsonElement args, string property)
    {
        if (args.ValueKind != JsonValueKind.Object
            || !args.TryGetProperty(property, out var value)
            || value.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var names = new List<string>();
        foreach (var item in value.EnumerateArray())
        {
            var name = item.ValueKind == JsonValueKind.String ? item.GetString()?.Trim() : null;
            if (!string.IsNullOrEmpty(name))
                names.Add(name!);
        }

        return names;
    }
}
