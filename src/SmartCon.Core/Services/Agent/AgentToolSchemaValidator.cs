using System.Globalization;
using System.Text.Json;

namespace SmartCon.Core.Services.Agent;

/// <summary>
/// Validates tool arguments against the subset of JSON Schema used by
/// AgentToolDefinition.InputSchemaJson (type, properties, required, enum,
/// minimum/maximum, items, minItems/maxItems, additionalProperties).
/// Lives in Core so plan validation (L0) and the eval harness share one
/// implementation. Unknown schema keywords are ignored on purpose: the subset
/// is closed and documented by the tool catalog tests.
/// </summary>
public static class AgentToolSchemaValidator
{
    private const int MaxDepth = 32;

    public static IReadOnlyList<string> Validate(string schemaJson, string argumentsJson)
    {
        JsonDocument schemaDocument;
        try
        {
            schemaDocument = JsonDocument.Parse(
                string.IsNullOrWhiteSpace(schemaJson) ? "{}" : schemaJson);
        }
        catch (JsonException ex)
        {
            return new[] { "Tool schema is not valid JSON: " + ex.Message };
        }

        using (schemaDocument)
        {
            JsonDocument argumentsDocument;
            try
            {
                argumentsDocument = JsonDocument.Parse(
                    string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson);
            }
            catch (JsonException ex)
            {
                return new[] { "Arguments are not valid JSON: " + ex.Message };
            }

            using (argumentsDocument)
            {
                var errors = new List<string>();
                FlagUndeclaredDocumentId(
                    schemaDocument.RootElement, argumentsDocument.RootElement, errors);
                ValidateValue(
                    schemaDocument.RootElement,
                    schemaDocument.RootElement,
                    argumentsDocument.RootElement,
                    "$",
                    0,
                    errors);
                return errors;
            }
        }
    }

    /// <summary>
    /// documentId is checked whatever <c>additionalProperties</c> says: a tool
    /// whose schema does not declare it ignores it, and a read would silently
    /// hit the ACTIVE document instead of the background model the call was
    /// aimed at (night run 2, C9-01).
    /// </summary>
    private static void FlagUndeclaredDocumentId(
        JsonElement schema,
        JsonElement arguments,
        List<string> errors)
    {
        if (arguments.ValueKind != JsonValueKind.Object
            || schema.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        var declared = schema.TryGetProperty("properties", out var properties)
                       && properties.ValueKind == JsonValueKind.Object
                       && properties.TryGetProperty(AgentDocumentRoutingArgument.Name, out _);
        if (declared)
            return;

        foreach (var member in arguments.EnumerateObject())
        {
            if (AgentDocumentRoutingArgument.IsName(member.Name))
            {
                errors.Add("$." + member.Name + ": " + AgentDocumentRoutingArgument.UndeclaredError);
            }
        }
    }

    private static void ValidateValue(
        JsonElement root,
        JsonElement schema,
        JsonElement value,
        string path,
        int depth,
        List<string> errors)
    {
        if (depth > MaxDepth)
        {
            errors.Add(path + ": schema nesting is too deep");
            return;
        }

        schema = AgentJsonSchema.Dereference(root, schema);
        if (schema.ValueKind != JsonValueKind.Object)
            return;

        if (schema.TryGetProperty("enum", out var allowed)
            && allowed.ValueKind == JsonValueKind.Array)
        {
            var matched = false;
            foreach (var option in allowed.EnumerateArray())
            {
                if (JsonEquals(option, value))
                {
                    matched = true;
                    break;
                }
            }

            if (!matched)
            {
                var options = new List<string>();
                foreach (var option in allowed.EnumerateArray())
                {
                    options.Add(option.ValueKind == JsonValueKind.String
                        ? "\"" + option.GetString() + "\""
                        : option.GetRawText());
                }

                errors.Add(path + ": value is not one of the allowed options (allowed: " +
                           string.Join(", ", options) + ")");
                return;
            }
        }

        var types = AgentJsonSchema.Types(schema);
        if (types.Length == 0)
            return;

        if (types.Length > 1)
        {
            if (value.ValueKind == JsonValueKind.Null
                && Array.IndexOf(types, "null") >= 0)
            {
                return;
            }

            foreach (var candidate in types)
            {
                if (string.Equals(candidate, "null", StringComparison.Ordinal))
                    continue;

                var attempt = new List<string>();
                ValidateTyped(root, schema, candidate, value, path, depth, attempt);
                if (attempt.Count == 0)
                    return;
            }

            errors.Add(path + ": expected " + string.Join(" or ", types));
            return;
        }

        ValidateTyped(root, schema, types[0], value, path, depth, errors);
    }

    private static void ValidateTyped(
        JsonElement root,
        JsonElement schema,
        string type,
        JsonElement value,
        string path,
        int depth,
        List<string> errors)
    {
        switch (type)
        {
            case "object":
                ValidateObject(root, schema, value, path, depth, errors);
                break;
            case "array":
                ValidateArray(root, schema, value, path, depth, errors);
                break;
            case "string":
                if (value.ValueKind != JsonValueKind.String)
                    errors.Add(path + ": expected a string");
                break;
            case "integer":
                if (!IsInteger(value))
                    errors.Add(path + ": expected an integer");
                else
                    ValidateRange(schema, value, path, errors);
                break;
            case "number":
                if (!IsNumber(value))
                    errors.Add(path + ": expected a number");
                else
                    ValidateRange(schema, value, path, errors);
                break;
            case "boolean":
                if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    errors.Add(path + ": expected a boolean");
                break;
            case "null":
                if (value.ValueKind != JsonValueKind.Null)
                    errors.Add(path + ": expected null");
                break;
        }
    }

    private static void ValidateRange(
        JsonElement schema,
        JsonElement value,
        string path,
        List<string> errors)
    {
        if (value.ValueKind != JsonValueKind.Number)
            return;

        var number = value.GetDouble();
        if (schema.TryGetProperty("minimum", out var minimum)
            && minimum.ValueKind == JsonValueKind.Number
            && number < minimum.GetDouble())
        {
            errors.Add(path + ": must be >= " + minimum.GetDouble().ToString(
                CultureInfo.InvariantCulture));
        }

        if (schema.TryGetProperty("maximum", out var maximum)
            && maximum.ValueKind == JsonValueKind.Number
            && number > maximum.GetDouble())
        {
            errors.Add(path + ": must be <= " + maximum.GetDouble().ToString(
                CultureInfo.InvariantCulture));
        }

        if (schema.TryGetProperty("exclusiveMinimum", out var exclusiveMinimum)
            && exclusiveMinimum.ValueKind == JsonValueKind.Number
            && number <= exclusiveMinimum.GetDouble())
        {
            errors.Add(path + ": must be > " + exclusiveMinimum.GetDouble().ToString(
                CultureInfo.InvariantCulture));
        }

        if (schema.TryGetProperty("exclusiveMaximum", out var exclusiveMaximum)
            && exclusiveMaximum.ValueKind == JsonValueKind.Number
            && number >= exclusiveMaximum.GetDouble())
        {
            errors.Add(path + ": must be < " + exclusiveMaximum.GetDouble().ToString(
                CultureInfo.InvariantCulture));
        }
    }

    private static void ValidateObject(
        JsonElement root,
        JsonElement schema,
        JsonElement value,
        string path,
        int depth,
        List<string> errors)
    {
        if (value.ValueKind != JsonValueKind.Object)
        {
            errors.Add(path + ": expected an object");
            return;
        }

        if (schema.TryGetProperty("required", out var required)
            && required.ValueKind == JsonValueKind.Array)
        {
            foreach (var property in required.EnumerateArray())
            {
                if (property.ValueKind != JsonValueKind.String)
                    continue;

                var name = property.GetString()!;
                if (!value.TryGetProperty(name, out _))
                    errors.Add(path + "." + name + ": required property is missing");
            }
        }

        var hasProperties = schema.TryGetProperty("properties", out var properties)
                            && properties.ValueKind == JsonValueKind.Object;
        var allowAdditional = !schema.TryGetProperty("additionalProperties", out var additional)
                              || additional.ValueKind != JsonValueKind.False;

        foreach (var member in value.EnumerateObject())
        {
            if (hasProperties && properties.TryGetProperty(member.Name, out var propertySchema))
            {
                ValidateValue(
                    root,
                    propertySchema,
                    member.Value,
                    path + "." + member.Name,
                depth + 1,
                errors);
                continue;
            }

            // Незадекларированный корневой documentId уже сообщён с пояснением маршрутизации.
            if (!allowAdditional
                && !(path == "$" && AgentDocumentRoutingArgument.IsName(member.Name)))
            {
                var suggestion = hasProperties ? SuggestPropertyName(member.Name, properties) : null;
                errors.Add(suggestion is null
                    ? path + "." + member.Name + ": unknown property"
                    : path + "." + member.Name + ": unknown property (did you mean '" + suggestion + "'?)");
            }
        }
    }

    /// <summary>Подбирает ближайшее допустимое имя свойства схемы для подсказки при ошибке валидации.</summary>
    private static string? SuggestPropertyName(string input, JsonElement properties)
    {
        if (string.IsNullOrWhiteSpace(input))
            return null;

        string? best = null;
        var bestDistance = int.MaxValue;
        foreach (var candidate in properties.EnumerateObject())
        {
            if (string.Equals(candidate.Name, input, StringComparison.OrdinalIgnoreCase))
                return candidate.Name;

            var distance = EditDistance(input, candidate.Name);
            if (distance < bestDistance)
            {
                bestDistance = distance;
                best = candidate.Name;
            }
        }

        var threshold = System.Math.Max(2, input.Length / 2);
        return bestDistance <= threshold ? best : null;
    }

    private static int EditDistance(string left, string right)
    {
        var previous = new int[right.Length + 1];
        var current = new int[right.Length + 1];
        for (var c = 0; c <= right.Length; c++)
            previous[c] = c;

        for (var r = 1; r <= left.Length; r++)
        {
            current[0] = r;
            for (var c = 1; c <= right.Length; c++)
            {
                var cost = char.ToLowerInvariant(left[r - 1]) == char.ToLowerInvariant(right[c - 1]) ? 0 : 1;
                current[c] = System.Math.Min(
                    System.Math.Min(current[c - 1] + 1, previous[c] + 1),
                    previous[c - 1] + cost);
            }

            (previous, current) = (current, previous);
        }

        return previous[right.Length];
    }

    private static void ValidateArray(
        JsonElement root,
        JsonElement schema,
        JsonElement value,
        string path,
        int depth,
        List<string> errors)
    {
        if (value.ValueKind != JsonValueKind.Array)
        {
            errors.Add(path + ": expected an array");
            return;
        }

        var length = value.GetArrayLength();
        if (schema.TryGetProperty("minItems", out var minItems)
            && minItems.ValueKind == JsonValueKind.Number
            && minItems.TryGetInt32(out var min)
            && length < min)
        {
            errors.Add(path + ": at least " + min + " item(s) are required");
        }

        if (schema.TryGetProperty("maxItems", out var maxItems)
            && maxItems.ValueKind == JsonValueKind.Number
            && maxItems.TryGetInt32(out var max)
            && length > max)
        {
            errors.Add(path + ": at most " + max + " item(s) are allowed");
        }

        if (!schema.TryGetProperty("items", out var items))
            return;

        var index = 0;
        foreach (var item in value.EnumerateArray())
        {
            ValidateValue(root, items, item, path + "[" + index + "]", depth + 1, errors);
            index++;
        }
    }

    private static bool IsInteger(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Number)
            return false;

        if (value.TryGetInt64(out _))
            return true;

        return value.TryGetDouble(out var number) && System.Math.Abs(number % 1) < double.Epsilon;
    }

    private static bool IsNumber(JsonElement value) =>
        value.ValueKind == JsonValueKind.Number;

    private static bool JsonEquals(JsonElement left, JsonElement right)
    {
        if (left.ValueKind != right.ValueKind)
        {
            if (IsNumber(left) && IsNumber(right))
                return left.GetDouble() == right.GetDouble();
            return false;
        }

        return left.ValueKind switch
        {
            JsonValueKind.String => string.Equals(
                left.GetString(), right.GetString(), StringComparison.Ordinal),
            JsonValueKind.Number => left.GetDecimal().ToString(CultureInfo.InvariantCulture) ==
                                    right.GetDecimal().ToString(CultureInfo.InvariantCulture),
            JsonValueKind.True or JsonValueKind.False => true,
            JsonValueKind.Null => true,
            _ => left.GetRawText() == right.GetRawText()
        };
    }
}
