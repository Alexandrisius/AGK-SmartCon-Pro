using System.Text.Json.Serialization;
using SmartCon.Revit.Agent.Tools.Families;

namespace SmartCon.Revit.Agent.Jobs.Actions;

/// <summary>
/// Spec, unit-argument, plan and undo models of the add action (extracted to
/// keep every partial under the size cap).
/// </summary>
public sealed partial class AddFamilyParametersJobAction
{
    internal sealed class AddFamilyParametersSpec
    {
        public AddFamilySelectSpec? Select { get; set; }

        public List<AddFamilyParameterRequest>? Parameters { get; set; }
    }

    internal sealed class AddFamilySelectSpec
    {
        public List<long>? FamilyIds { get; set; }

        public List<string>? FamilyUniqueIds { get; set; }

        [JsonPropertyName("familyNames")]
        public List<string>? FamilyNames { get; set; }

        public string? NameContains { get; set; }

        /// <summary>Фильтр по началу имени семейства (без учёта регистра).</summary>
        [JsonPropertyName("nameStartsWith")]
        public string? NameStartsWith { get; set; }

        public List<long>? CategoryIds { get; set; }

        /// <summary>
        /// Category NAMES (display name, OST_* or id) — the same selector the
        /// agent already uses on set_parameters; resolved into ids before the
        /// family match (v16 live run, D3: the key used to be rejected).
        /// </summary>
        [JsonPropertyName("categoryNames")]
        public List<string>? CategoryNames { get; set; }

        [JsonPropertyName("categories")]
        public List<string>? Categories { get; set; }

        public int? Limit { get; set; }

        /// <summary>Ограничение выборки размещёнными семействами (для широких селекторов true по умолчанию; false включает и библиотеку).</summary>
        [JsonPropertyName("placedOnly")]
        public bool? PlacedOnly { get; set; }

        /// <summary>Выбрать только неразмещённые библиотечные семейства (отдельный второй этап после размещённых).</summary>
        [JsonPropertyName("unplacedOnly")]
        public bool UnplacedOnly { get; set; }
    }

    private sealed class AddFamilyUnitArgs
    {
        public long FamilyId { get; set; }

        public string? FamilyUniqueId { get; set; }

        public string FamilyName { get; set; } = string.Empty;

        public List<AddFamilyParameterRequest>? Parameters { get; set; }

        public string? Error { get; set; }
    }

    /// <summary>
    /// One parameter of the per-family plan: an add, or a skip with the reason
    /// (the name already exists — the migration idempotency case).
    /// </summary>
    private sealed class AddFamilyPlanEntry
    {
        public string Name { get; set; } = string.Empty;

        public string? StorageType { get; set; }

        public string? Group { get; set; }

        public bool IsInstance { get; set; }

        public bool IsShared { get; set; }

        public string? Formula { get; set; }

        public string Action { get; set; } = "add";

        public string? Reason { get; set; }

        /// <summary>The scope of the ALREADY-PRESENT same-name parameter
        /// (skip rows only) — the current-state fact the preview owes the
        /// operator (live v18 wave 11: oldValue used to echo the request).</summary>
        public string? ExistingScope { get; set; }
    }

    private sealed class AddFamilyPlan
    {
        public List<AddFamilyPlanEntry> Entries { get; } = new();

        public int ChangeCount { get; set; }

        public List<string> Warnings { get; } = new();
    }

    /// <summary>
    /// The CURRENT state of one requested name inside this family — the
    /// preview's oldValue (live v18 wave 11: it used to repeat the requested
    /// specification, so "already present" was indistinguishable from "will be
    /// added" and the model had to re-check families after the fact).
    /// </summary>
    private sealed class AddFamilyCurrentState
    {
        public string Name { get; set; } = string.Empty;

        /// <summary>True only when a same-name parameter already exists.</summary>
        public bool Exists { get; set; }

        /// <summary>instance|type of the existing parameter (when it exists).</summary>
        public string? ExistingScope { get; set; }

        public bool WillAdd { get; set; }
    }

    /// <summary>
    /// Expected/verification state per parameter: the read-back proves the
    /// parameter exists on the family types with the formula applied.
    /// </summary>
    private sealed class AddFamilyEntryState
    {
        public string Name { get; set; } = string.Empty;

        public string Scope { get; set; } = "type";

        public string? Formula { get; set; }
    }

    /// <summary>
    /// Backup-based undo: the pre-edit .rfa is the honest rollback path (a
    /// reload changes family ids, so value replay is not).
    /// </summary>
    private sealed class AddFamilyUndoPlan
    {
        public string? FamilyName { get; set; }

        public string? BackupPath { get; set; }

        public string? NewFamilyUniqueId { get; set; }
    }
}
