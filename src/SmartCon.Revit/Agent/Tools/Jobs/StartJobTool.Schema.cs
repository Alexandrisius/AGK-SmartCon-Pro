namespace SmartCon.Revit.Agent.Tools.Jobs;

/// <summary>
/// JSON-схема входных параметров инструмента <c>start_job</c> (вынесена в partial-файл для соблюдения лимита размера).
/// </summary>
public sealed partial class StartJobTool
{
    /// <summary>Полная JSON-схема аргументов <c>start_job</c>, передаваемая LLM-провайдерам.</summary>
    private const string JobInputSchema = """
{
  "type": "object",
  "properties": {
    "action": { "type": "string", "enum": ["rename_views", "set_parameters", "remap_parameter_values", "map_family_parameters", "replace_family_parameter", "add_family_parameter", "set_family_parameter_scope"], "description": "Required for preview; an APPLY may omit it - the runner resolves the action from the stored preview by previewDigest. rename_views and set_parameters handle up to 5000 units; remap_parameter_values copies source->target values across up to 20000 project elements in one job (deduplicating unique ElementTypes when all pairs use scope='type'); the family actions (map_family_parameters, replace_family_parameter, add_family_parameter, set_family_parameter_scope) are hard-capped at 200 family units per job." },
    "spec": {
      "type": "object",
      "properties": {
        "select": {
          "type": "object",
          "properties": {
            "viewIds": { "type": "array", "items": { "type": "integer" } },
            "elementIds": { "type": "array", "items": { "type": "integer" } },
            "nameContains": { "type": "string" },
            "nameStartsWith": { "type": "string", "description": "Prefix match on name (supported by rename_views and family jobs)" },
            "nameEndsWith": { "type": "string" },
            "viewTypes": { "type": "array", "items": { "type": "string" } },
            "types": { "type": "array", "items": { "type": "string" } },
            "viewType": { "type": "string" },
            "type": { "type": "string" },
            "levelIds": { "type": "array", "items": { "type": "integer" } },
            "folders": { "type": "array", "items": { "type": "string" } },
            "folder": { "type": "string" },
            "templateName": { "type": "string" },
            "template": { "type": "string" },
            "templateId": { "type": "integer" },
            "hasTemplate": { "type": "boolean" },
            "isTemplate": { "type": "boolean" },
            "includeTemplates": { "type": "boolean" },
            "excludeTemplates": { "type": "boolean" },
            "excludeSheets": { "type": "boolean" },
            "sheetNumber": { "type": "string" },
            "onSheet": { "type": "boolean" },
            "familyIds": { "type": "array", "items": { "type": "integer" } },
            "familyUniqueIds": { "type": "array", "items": { "type": "string" } },
            "familyNames": { "type": "array", "items": { "type": "string" }, "maxItems": 200, "description": "Family names to include; stable across reloads (preferred over familyIds which change on every reload). set_parameters: any-of — one job over several families" },
            "categoryIds": { "type": "array", "items": { "type": "integer" } },
            "categoryNames": { "type": "array", "items": { "type": "string" }, "description": "Category display names, OST_* enum names or ids; set_parameters, remap_parameter_values and the family jobs (add_family_parameter, map_family_parameters) accept them" },
            "categories": { "type": "array", "items": { "type": "string" }, "description": "Alias for categoryNames accepted by set_parameters, remap_parameter_values and family jobs" },
            "placedOnly": { "type": "boolean", "description": "Family jobs only: narrow to families with at least one placed instance. Defaults to TRUE for broad selectors (categoryNames/nameContains/nameStartsWith without familyNames/familyIds) so the unplaced library is skipped unless you pass placedOnly:false" },
            "unplacedOnly": { "type": "boolean", "default": false, "description": "Family jobs only: narrow to UNPLACED library families (for a separate second stage after placed families)" },
            "typeIds": { "type": "array", "items": { "type": "integer" } },
            "familyName": { "type": "string" },
            "typeName": { "type": "string" },
            "conditions": {
              "type": "array",
              "items": {
                "type": "object",
                "properties": {
                  "parameter": { "type": "string" },
                  "op": { "type": "string", "enum": ["eq", "neq", "gt", "gte", "lt", "lte", "contains", "startsWith", "endsWith", "in", "notIn", "exists", "notExists"] },
                  "value": {},
                  "unit": { "type": "string" }
                },
                "required": ["parameter", "op"]
              }
            },
            "logic": { "type": "string", "enum": ["and", "or"] },
            "includeTypeParameters": { "type": "boolean" },
            "systemName": { "type": "string", "description": "set_parameters only: exact MEP system name (see list_mep_systems); the selection becomes the members of that system — terminal elements + base equipment, plus pipes and fittings for piping systems / ducts and fittings for mechanical systems" },
            "systemDomain": { "type": "string", "enum": ["piping", "mechanical", "electrical"], "description": "set_parameters only: optional domain filter for systemName" },
            "includeSubComponents": { "type": "boolean", "default": false, "description": "set_parameters only: recursively add nested sub-components (shared nested family instances like flanges) of every selected element, up to depth 3, so they receive the parameter too" },
            "limit": { "type": "integer", "minimum": 1 }
          }
        },
        "rename": {
          "type": "object",
          "properties": {
            "find": { "type": "string" },
            "replace": { "type": "string" },
            "prefix": { "type": "string" },
            "suffix": { "type": "string" },
            "setName": { "type": "string", "description": "Supports {n}, {name}, {index}." },
            "numbering": {
              "type": "object",
              "properties": {
                "start": { "type": "integer" },
                "step": { "type": "integer" },
                "padding": { "type": "integer", "minimum": 0 },
                "format": { "type": "string", "description": "Default {base}_{n}." }
              }
            }
          }
        },
        "filter": {
          "type": "object",
          "description": "remap_parameter_values alias for spec.select (accepts categories/categoryNames, familyIds/familyNames, typeIds, levelIds, elementIds, limit)"
        },
        "mapping": {
          "type": "array",
          "description": "remap_parameter_values alias for spec.mappings: 1..20 {source, target, scope?} pairs.",
          "items": {
            "type": "object",
            "properties": {
              "scope": { "type": "string", "enum": ["instance", "type"], "description": "Shorthand scope applied to source and target when omitted inside them" },
              "source": {
                "type": "object",
                "properties": {
                  "name": { "type": "string" },
                  "scope": { "type": "string", "enum": ["instance", "type"] },
                  "guid": { "type": "string" }
                }
              },
              "target": {
                "type": "object",
                "properties": {
                  "name": { "type": "string" },
                  "scope": { "type": "string", "enum": ["instance", "type"] },
                  "guid": { "type": "string" }
                }
              }
            }
          }
        },
        "mappings": {
          "type": "array",
          "description": "One source->target per mapping (map_family_parameters: max 200 family units; remap_parameter_values: alias 'mapping', max 20 pairs, up to 20000 elements; optional shorthand 'scope': 'instance'|'type' on a pair).",
          "items": {
            "type": "object",
            "properties": {
              "scope": { "type": "string", "enum": ["instance", "type"], "description": "remap_parameter_values shorthand scope applied to source and target when omitted inside them" },
              "source": {
                "type": "object",
                "properties": {
                  "name": { "type": "string" },
                  "scope": { "type": "string", "enum": ["instance", "type"] },
                  "guid": { "type": "string" }
                }
              },
              "target": {
                "type": "object",
                "properties": {
                  "name": { "type": "string" },
                  "scope": { "type": "string", "enum": ["instance", "type"] },
                  "guid": { "type": "string" }
                }
              },
              "mode": { "type": "string", "enum": ["values", "formula", "formula_repointed"] },
              "typeNames": { "type": "array", "items": { "type": "string" } },
              "createTarget": { "type": "boolean", "default": false, "description": "Create the missing target parameter from a shared definition (inherits the source's scope — type or instance — as well as spec and group unless targetGroup overrides the group); a definition written to the shared parameter file is not reverted by job undo" },
              "skipIfSourceMissing": { "type": "boolean", "default": false, "description": "A mapping whose source parameter is absent in a family becomes a reported skip instead of failing that family unit - one universal mapping list covers families with different parameter signatures" },
              "formulaSnapshot": { "type": "boolean", "default": false, "description": "Intentional static snapshot of a formula-driven source: opts the mapping OUT of the values-to-formula_repointed auto-escalation" },
              "formulaProtect": { "type": "boolean", "default": false, "description": "Affects ONLY the target formulas built by formula_repointed (existing source parameter formulas are NEVER modified): never rewrite this mapping's source name inside OTHER target formulas - the hybrid duplicate keeps reading the original source (e.g. a size_lookup key argument) until the removal stage; values still transfer. Note: size_lookup key arguments match table columns BY ORDER (Autodesk docs), so a plain repoint is value-safe when the target carries the same values - this flag is the explicit hybrid choice" },
              "targetGroup": { "type": "string", "description": "Parameter group for a createTarget parameter (PG_DATA, PG_TEXT, PG_GEOMETRY, ...); without it the created target inherits the SOURCE's group - a vendor text parameter sitting in the wrong group would drag the duplicate there too. The family-side group only: a project shared-parameter binding of the same GUID still owns what the properties palette shows" },
              "formulaUnit": { "type": "string", "description": "Explicit unit constant for formula_repointed when the target spec differs from the source (Autodesk: a bare 1 makes Revit guess units): formulaUnit=mm wraps a Length formula as '(F) / 1 mm' (number of mm) or a Number as '(F) * 1 mm' (length). Use for a customer parameter of a different data type" }
            }
          }
        },
        "replacements": {
          "type": "array",
          "description": "replace_family_parameter only: source->target shared definition pairs; at most 50 per job. The target definition must already exist in the shared parameter file; the source keeps its scope, values, formulas and labels.",
          "items": {
            "type": "object",
            "properties": {
              "source": {
                "type": "object",
                "properties": {
                  "name": { "type": "string" },
                  "guid": { "type": "string" }
                }
              },
              "target": {
                "type": "object",
                "properties": {
                  "name": { "type": "string" },
                  "guid": { "type": "string" }
                }
              }
            }
          }
        },
        "parameter": { "type": "string", "description": "set_parameters only (a plain parameter-name string). set_family_parameter_scope uses parameterRef instead — an object cannot live under this shared key" },
        "parameterRef": {
          "type": "object",
          "description": "set_family_parameter_scope only: the parameter to switch, by name and/or shared GUID",
          "properties": {
            "name": { "type": "string" },
            "guid": { "type": "string" }
          },
          "additionalProperties": false
        },
        "guid": { "type": "string" },
        "builtInParameter": { "type": "string" },
        "scope": { "type": "string", "enum": ["instance", "type"] },
        "isInstance": { "type": "boolean", "description": "set_family_parameter_scope only: the target scope of the parameter (true = instance, false = type). MakeType/MakeInstance keeps per-type values and formulas; a parameter referenced by another formula cannot switch — the item fails with a replace_family_parameter hint" },
        "value": { "type": "string" },
        "unit": { "type": "string" },
        "parameters": {
          "type": "array",
          "minItems": 1,
          "maxItems": 50,
          "description": "add_family_parameter only: parameters to add to every selected family (one family = one unit with its own open/transaction/load-back). A shared definition must already exist in the active shared parameter file (create it once with the single tool); existing names are reported as skips, not errors. formula assigns an authored formula right after creation.",
          "items": {
            "type": "object",
            "properties": {
              "name": { "type": "string" },
              "storageType": { "type": "string", "description": "length | ductSize | pipeSize | distance | area | volume | angle | number | integer | text | yesno | material" },
              "group": { "type": "string" },
              "isInstance": { "type": "boolean", "default": false },
              "matchInstanceSource": { "type": "string", "description": "Inherit isInstance from the source parameter of THIS family (vendor libraries mix type/instance scope of the same name); takes precedence over isInstance — one job then covers a mixed library instead of per-signature scope jobs. A family without the source parameter skips this parameter with a reason" },
              "isShared": { "type": "boolean", "default": false },
              "guid": { "type": "string" },
              "initialValue": { "type": "string" },
              "unit": { "type": "string" },
              "formula": { "type": "string", "description": "Authored formula; unit literals neutralize a dimension (X / 1 kg); references to operator-character names (hyphen, plus...) are auto-wrapped in [brackets] - Revit's documented escape" }
            },
            "required": ["name", "storageType"],
            "additionalProperties": false
          }
        },
        "values": {
          "type": "array",
          "maxItems": 200,
          "description": "set_parameters only: several {select, value} pairs in one job (up to 200) - one preview and one apply for N groups instead of N sequential jobs. parameter/guid/scope/unit are shared by every entry. For scope=type, select.typeIds (without instance filters) or select.elementIds with type ids resolves directly to unique ElementTypes (1 unit per type). Mutually exclusive with select/value.",
          "items": {
            "type": "object",
            "properties": {
              "select": { "type": "object", "description": "Same selector keys as spec.select" },
              "value": { "type": "string" }
            },
            "required": ["select", "value"],
            "additionalProperties": false
          }
        }
      }
    },
    "mode": { "type": "string", "enum": ["preview", "apply", "resume"], "description": "Optional alias for dryRun/resumeJobId; dryRun and resumeJobId remain the primary contract." },
    "dryRun": { "type": "boolean", "default": true },
    "previewDigest": { "type": "string" },
    "resumeJobId": { "type": "string" },
    "goal": { "type": "string" },
    "savePolicy": { "type": "string", "enum": ["after_each_batch", "every_n_minutes", "never"], "default": "never" },
    "batchSize": { "type": "integer", "minimum": 1, "maximum": 500, "default": 50 },
    "onError": { "type": "string", "enum": ["continue", "abort"] },
    "rollbackOnError": { "type": "boolean", "default": false },
    "maxItems": { "type": "integer", "minimum": 1, "maximum": 20000, "default": 1000, "description": "Upper bound for selected units (<=20000; default 1000, or 20000 for remap_parameter_values). Per-action caps still apply: remap_parameter_values 20000, rename_views/set_parameters 5000, map_family_parameters/replace_family_parameter 200. allowLargeJobs only acknowledges apply/resume above 200 units; it does not raise an action cap." },
    "allowLargeJobs": { "type": "boolean", "default": false, "description": "Required to apply/resume more than 200 units; a preview cannot grant it." },
    "includeSample": { "type": "boolean", "description": "Default true for preview, false for apply/resume; set false to omit the preview sample." }
  },
  "required": [],
  "additionalProperties": false
}
""";
}
