using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SmartCon.Core.Services.Agent;

/// <summary>
/// Скалярные коэрсии, сопоставление алиасов имён свойств и утилиты форматирования путей
/// для <see cref="AgentToolInputRepair"/>.
/// </summary>
public static partial class AgentToolInputRepair
{
    /// <summary>Приводит скалярное значение к ожидаемому типу JSON-схемы (string/integer/number/boolean).</summary>
    private static JsonNode CoerceScalar(
        string type,
        JsonNode value,
        string path,
        List<string> repairs,
        ref bool changed,
        int depth)
    {
        if (value is not JsonValue jsonValue)
            return value;

        var kind = jsonValue.GetValueKind();
        switch (type)
        {
            case "string":
                if (kind == JsonValueKind.Number)
                {
                    var text = jsonValue.ToJsonString();
                    repairs.Add(Describe(path, depth, "coerced number " + text + " to string"));
                    changed = true;
                    return JsonValue.Create(text)!;
                }

                if (kind == JsonValueKind.True || kind == JsonValueKind.False)
                {
                    var text = kind == JsonValueKind.True ? "true" : "false";
                    repairs.Add(Describe(path, depth, "coerced boolean " + text + " to string"));
                    changed = true;
                    return JsonValue.Create(text)!;
                }

                break;

            case "integer":
                if (kind == JsonValueKind.String
                    && TryParseInteger(jsonValue.GetValue<string>(), out var integer))
                {
                    repairs.Add(Describe(
                        path, depth,
                        "coerced \"" + jsonValue.GetValue<string>() + "\" to integer"));
                    changed = true;
                    return JsonValue.Create(integer)!;
                }

                break;

            case "number":
                if (kind == JsonValueKind.String
                    && TryParseNumber(jsonValue.GetValue<string>(), out var number))
                {
                    repairs.Add(Describe(
                        path, depth,
                        "coerced \"" + jsonValue.GetValue<string>() + "\" to number"));
                    changed = true;
                    return JsonValue.Create(number)!;
                }

                break;

            case "boolean":
                if (kind == JsonValueKind.String
                    && TryParseBoolean(jsonValue.GetValue<string>(), out var boolean))
                {
                    var text = boolean ? "true" : "false";
                    repairs.Add(Describe(
                        path, depth, "coerced \"" + text + "\" to boolean"));
                    changed = true;
                    return JsonValue.Create(boolean)!;
                }

                break;
        }

        return value;
    }

    /// <summary>Ищет алиас свойства объекта без учёта регистра или в snake_case/kebab-case.</summary>
    private static string? FindAlias(JsonObject value, string name)
    {
        string? caseInsensitive = null;
        string? separated = null;
        foreach (var member in value)
        {
            if (caseInsensitive is null
                && string.Equals(member.Key, name, StringComparison.OrdinalIgnoreCase))
            {
                caseInsensitive = member.Key;
            }

            if (separated is null
                && (member.Key.IndexOf('_') >= 0 || member.Key.IndexOf('-') >= 0))
            {
                var camel = ToCamelCase(member.Key);
                if (string.Equals(camel, name, StringComparison.Ordinal))
                    separated = member.Key;
            }
        }

        return caseInsensitive ?? separated;
    }

    private static string? ToCamelCase(string name)
    {
        if (name.IndexOf('_') < 0 && name.IndexOf('-') < 0)
            return null;

        var parts = name.Split(new[] { '_', '-' }, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
            return null;

        var builder = new System.Text.StringBuilder(parts[0].ToLowerInvariant());
        for (var index = 1; index < parts.Length; index++)
        {
            var part = parts[index].ToLowerInvariant();
            if (part.Length == 0)
                continue;

            builder.Append(char.ToUpperInvariant(part[0]));
            builder.Append(part.Substring(1));
        }

        return builder.ToString();
    }

    private static string? SchemaType(JsonElement schema) =>
        schema.ValueKind == JsonValueKind.Object
        && schema.TryGetProperty("type", out var type)
        && type.ValueKind == JsonValueKind.String
            ? type.GetString()
            : null;

    private static bool TryParseInteger(string text, out long value)
    {
        if (long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out value))
            return true;

        if (double.TryParse(
                text, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
            && !double.IsNaN(parsed)
            && !double.IsInfinity(parsed)
            && parsed == System.Math.Truncate(parsed)
            && parsed >= long.MinValue
            && parsed <= long.MaxValue)
        {
            value = (long)parsed;
            return true;
        }

        value = 0;
        return false;
    }

    private static bool TryParseNumber(string text, out double value)
    {
        if (double.TryParse(
                text, NumberStyles.Float, CultureInfo.InvariantCulture, out value))
        {
            return !double.IsNaN(value) && !double.IsInfinity(value);
        }

        return false;
    }

    private static bool TryParseBoolean(string text, out bool value)
    {
        var trimmed = text.Trim();
        if (bool.TryParse(trimmed, out value))
            return true;

        if (trimmed == "1")
        {
            value = true;
            return true;
        }

        if (trimmed == "0")
        {
            value = false;
            return true;
        }

        return false;
    }

    private static string JoinPath(string path, string name) =>
        string.IsNullOrEmpty(path) ? name : path + "." + name;

    private static string Describe(string path, int depth, string message) =>
        depth > 1 && !string.IsNullOrEmpty(path) ? path + ": " + message : message;
}
