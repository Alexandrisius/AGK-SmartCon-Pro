using System.Text.Json.Serialization;
using SmartCon.Revit.Agent.Tools.Families;

namespace SmartCon.Revit.Agent.Jobs.Actions;

/// <summary>
/// Spec, unit-argument, preview-state and plan models of the family mapping
/// action (extracted from the core file to keep every partial under the size cap).
/// </summary>
public sealed partial class MapFamilyParametersJobAction
{
    public sealed class MapFamilyParametersSpec
    {
        public MapFamilySelectSpec? Select { get; set; }

        public List<MapFamilyMappingSpec>? Mappings { get; set; }
    }

    public sealed class MapFamilySelectSpec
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

        /// <summary>Category names (display/OST_*/id) — resolved like set_parameters (v16 D3).</summary>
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

    public sealed class MapFamilyMappingSpec
    {
        public MapFamilyParameterRef? Source { get; set; }

        public MapFamilyParameterRef? Target { get; set; }

        public string? Mode { get; set; }

        public List<string>? TypeNames { get; set; }

        /// <summary>Create the target parameter from a shared definition when it is missing (#431).</summary>
        [JsonPropertyName("createTarget")]
        public bool CreateTarget { get; set; }

        /// <summary>
        /// A mapping whose source parameter is absent in THIS family becomes a
        /// reported skip instead of failing the whole unit: one universal
        /// mapping list then covers families with different parameter
        /// signatures (live feedback v17 — one missing source name killed the
        /// whole family unit).
        /// </summary>
        [JsonPropertyName("skipIfSourceMissing")]
        public bool SkipIfSourceMissing { get; set; }

        /// <summary>
        /// Explicit unit constant for the ×1/÷1 wrap when the target spec
        /// differs from the source (Autodesk: a bare 1 makes Revit guess the
        /// units): "mm" turns a Length formula into a number of millimetres
        /// ("(F) / 1 mm") or a number into a length ("(F) * 1 mm").
        /// </summary>
        [JsonPropertyName("formulaUnit")]
        public string? FormulaUnit { get; set; }

        /// <summary>
        /// Escape hatch to keep an INTENTIONAL static snapshot of a
        /// formula-driven source: without it mode=values auto-escalates to
        /// formula_repointed (the owner rule: duplicates live the same
        /// formulas — a silent snapshot is the failure mode of the live
        /// migration).
        /// </summary>
        [JsonPropertyName("formulaSnapshot")]
        public bool FormulaSnapshot { get; set; }

        /// <summary>
        /// Never rewrite this mapping's source name inside the formulas of
        /// OTHER parameters (live v18 wave 9): the hybrid workflow keeps the
        /// duplicates reading the original source (e.g. a size_lookup key
        /// argument) until the removal stage. Values still transfer. Note the
        /// real lookup semantics: key arguments match table columns BY ORDER
        /// (Autodesk: "Revit ignores the parameter names and the column
        /// headings"), so a plain repoint is value-safe when the target
        /// carries the same values — this flag is the explicit hybrid choice,
        /// not a crash guard.
        /// </summary>
        [JsonPropertyName("formulaProtect")]
        public bool FormulaProtect { get; set; }

        /// <summary>
        /// Parameter group for a createTarget parameter (live v18 wave 9):
        /// without it the target inherits the SOURCE's group (a vendor text
        /// parameter sitting in "Текст" dragged the customer's duplicate
        /// there too). Accepts the same tokens as add_family_parameter's
        /// group (PG_DATA, PG_TEXT, ...).
        /// </summary>
        [JsonPropertyName("targetGroup")]
        public string? TargetGroup { get; set; }
    }

    public sealed class MapFamilyParameterRef
    {
        public string? Name { get; set; }

        public string? Scope { get; set; }

        [JsonPropertyName("guid")]
        public string? SharedParameterGuid { get; set; }
    }

    private sealed class MapFamilyUnitArgs
    {
        public long FamilyId { get; set; }

        public string? FamilyUniqueId { get; set; }

        public string FamilyName { get; set; } = string.Empty;

        public List<MapFamilyMappingSpec>? Mappings { get; set; }

        public string? Error { get; set; }
    }

    private sealed class FamilyMapState
    {
        public List<FamilyMapTypeState> Types { get; init; } = new();

        /// <summary>Targets this unit would create when createTarget mappings are present.</summary>
        public List<FamilyMapCreateState>? WouldCreateTargets { get; set; }

        /// <summary>Targets whose live formula the apply must have set (mode
        /// formula/formula_repointed): the verify reads them back into
        /// FormulaTransferred so the report proves the formula moved.</summary>
        public List<string>? FormulaTargets { get; set; }

        /// <summary>FormulaTargets whose project-side values matched the source
        /// after load-back — the independent proof the formula lives (a dead
        /// formula would diverge on any type value difference).</summary>
        public List<string>? FormulaTransferred { get; set; }
    }

    private sealed class FamilyMapTypeState
    {
        public string TypeName { get; init; } = string.Empty;

        public List<FamilyMapValueState> Targets { get; init; } = new();
    }

    private sealed class FamilyMapValueState
    {
        public string Name { get; init; } = string.Empty;

        public string Scope { get; init; } = string.Empty;

        public string Storage { get; init; } = string.Empty;

        public string Value { get; init; } = string.Empty;
    }

    /// <summary>Preview marker of a target parameter the apply would create (#431).</summary>
    private sealed class FamilyMapCreateState
    {
        public string Name { get; init; } = string.Empty;

        public string Scope { get; init; } = string.Empty;

        public string Spec { get; init; } = string.Empty;
    }

    private sealed class FamilyMapUndoPlan
    {
        public string? FamilyName { get; set; }

        public string? BackupPath { get; set; }

        public string? NewFamilyUniqueId { get; set; }

        public List<FamilyUndoOperation> Ops { get; set; } = new();
    }

    private sealed class MapPlanEntry
    {
        public required MapFamilyParameterRef Source { get; init; }

        public required MapFamilyParameterRef Target { get; init; }

        public required string SourceName { get; init; }

        public required string TargetName { get; init; }

        public required string Scope { get; init; }

        public required string Storage { get; init; }

        public required string Mode { get; init; }

        public required HashSet<string> TypeNames { get; init; }

        public string? FormulaToApply { get; init; }

        public bool ClearTargetFormula { get; init; }

        /// <summary>The target parameter does not exist yet and must be created at apply time.</summary>
        public bool CreateTarget { get; init; }

        public bool TargetIsInstance { get; init; }

        /// <summary>Explicit parameter-group token for the created target (targetGroup; null = inherit the source group).</summary>
        public string? TargetGroup { get; init; }
    }

    private sealed class FamilyMapPlan
    {
        public List<MapPlanEntry> Entries { get; } = new();

        public List<FamilyUndoOperation> UndoOps { get; } = new();

        public List<FamilyMapCreateState> Creates { get; } = new();

        /// <summary>Per-mapping skips (skipIfSourceMissing): shown in the unit preview/apply result.</summary>
        public List<string> Warnings { get; } = new();

        /// <summary>Formula-driven SOURCE names among this unit's mappings: the
        /// per-unit feed of JobPreview.FormulaDrivenSources.</summary>
        public List<string> FormulaDrivenSources { get; set; } = new();

        /// <summary>Mappings skipped by skipIfSourceMissing in THIS family: the
        /// feed of the unit's SkipReason so skippedByReason stops lying
        /// "already_matches" (live v18 wave 9).</summary>
        public int SkippedMappings { get; set; }

        public FamilyMapState Expected { get; set; } = new();

        public FamilyMapState Actual { get; set; } = new();

        public int ChangeCount { get; set; }
    }
}
