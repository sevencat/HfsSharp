using System.Globalization;
using System.Text.Json.Nodes;

namespace HfsSharp.Http;

/// <summary>
/// Type assertions ported from HFS's <c>apiAssertTypes</c>. Types accept the same
/// underscore suffix convention, e.g. <c>string_undefined</c> allows a missing value.
/// </summary>
public static class ApiParams
{
    public static void AssertTypes(JsonObject parameters, string types, params string[] names)
    {
        var allowed = types.Split('_', StringSplitOptions.RemoveEmptyEntries);
        var allowUndefined = allowed.Contains("undefined", StringComparer.Ordinal);
        foreach (var name in names)
        {
            var node = parameters.TryGetPropertyValue(name, out var value) ? value : null;
            if (node is null && allowUndefined)
                continue;
            if (!allowed.Any(type => IsType(node, type)))
                throw new ApiException(HfsUris.HttpBadRequest, "bad " + name);
        }
    }

    public static string String(JsonObject parameters, string name, string fallback = "")
    {
        if (!parameters.TryGetPropertyValue(name, out var node) || node is not JsonValue value)
            return fallback;
        return value.TryGetValue<string>(out var text) ? text : fallback;
    }

    public static string RequireString(JsonObject parameters, string name)
    {
        AssertTypes(parameters, "string", name);
        return String(parameters, name);
    }

    public static int Int(JsonObject parameters, string name, int fallback = 0)
    {
        if (!parameters.TryGetPropertyValue(name, out var node) || node is not JsonValue value)
            return fallback;
        if (value.TryGetValue<int>(out var number))
            return number;
        if (value.TryGetValue<long>(out var longNumber) && longNumber is >= int.MinValue and <= int.MaxValue)
            return (int)longNumber;
        if (value.TryGetValue<string>(out var text) && int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
            return parsed;
        return fallback;
    }

    public static int? OptionalInt(JsonObject parameters, string name)
    {
        if (!parameters.TryGetPropertyValue(name, out var node) || node is null)
            return null;
        AssertTypes(parameters, "number", name);
        return Int(parameters, name);
    }

    public static bool Bool(JsonObject parameters, string name, bool fallback = false)
    {
        if (!parameters.TryGetPropertyValue(name, out var node) || node is not JsonValue value)
            return fallback;
        return value.TryGetValue<bool>(out var result) ? result : fallback;
    }

    public static JsonArray Array(JsonObject parameters, string name)
    {
        AssertTypes(parameters, "array_undefined", name);
        return parameters[name] as JsonArray ?? new JsonArray();
    }

    public static IReadOnlyList<string> StringArray(JsonObject parameters, string name)
    {
        var array = Array(parameters, name);
        var result = new List<string>(array.Count);
        foreach (var item in array)
        {
            if (item is JsonValue value && value.TryGetValue<string>(out var text))
                result.Add(text);
            else
                throw new ApiException(HfsUris.HttpBadRequest, "bad " + name);
        }
        return result;
    }

    private static bool IsType(JsonNode? node, string type) => type switch
    {
        "string" => node is JsonValue value && value.TryGetValue<string>(out _),
        "number" => node is JsonValue value && (value.TryGetValue<double>(out _) || value.TryGetValue<int>(out _) || value.TryGetValue<long>(out _)),
        "integer" => node is JsonValue value && (value.TryGetValue<int>(out _) || value.TryGetValue<long>(out _)),
        "boolean" or "bool" => node is JsonValue value && value.TryGetValue<bool>(out _),
        "array" => node is JsonArray,
        "object" => node is JsonObject,
        "null" or "undefined" => node is null,
        _ => false,
    };
}
