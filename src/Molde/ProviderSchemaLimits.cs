using System.Text;
using System.Text.Json;

namespace Molde;

internal sealed class ProviderSchemaLimits(SchemaDocument document, SchemaDialect dialect)
{
    private const int MaxGraphVisits = 100_000;
    private const int MaxGraphDepth = 256;
    private const int OpenAiDepth = 10;
    private const int OpenAiProperties = 5_000;
    private const int OpenAiStrings = 120_000;
    private const int OpenAiEnumValues = 1_000;
    private const int OpenAiLargeEnumStrings = 15_000;
    private const int AnthropicOptional = 24;
    private const int AnthropicUnions = 16;
    private readonly bool _openAi = dialect == SchemaDialect.OpenAIStrict;
    private readonly bool _anthropic = DialectRules.IsAnthropic(dialect);
    private readonly Dictionary<string, (int Descent, int Optional)> _active = new(StringComparer.Ordinal);
    private readonly HashSet<string> _visited = new(StringComparer.Ordinal);
    private int _visits;
    private int _properties;
    private int _enumValues;
    private long _strings;
    private int _optionalParameters;
    private int _unionParameters;

    public static void Check(SchemaDocument document, SchemaDialect dialect)
    {
        var limits = new ProviderSchemaLimits(document, dialect);
        limits.CountSerialized("");
        limits.WalkGraph("", nesting: 0, descent: 0, optional: 0);
        if (document[""].TryGetProperty("$defs", out JsonElement definitions))
        {
            foreach (JsonProperty definition in definitions.EnumerateObject())
            {
                string path = JsonPointer.Append("/$defs", definition.Name);
                if (!limits._visited.Contains(path))
                {
                    limits.WalkGraph(path, nesting: 0, descent: 0, optional: 0);
                }
            }
        }
    }

    private void CountSerialized(string path)
    {
        if (!_openAi || document[path].ValueKind != JsonValueKind.Object)
        {
            return;
        }

        foreach (JsonProperty keyword in document[path].EnumerateObject())
        {
            string location = JsonPointer.Append(path, keyword.Name);
            switch (keyword.Name)
            {
                case "$defs" or "properties":
                    foreach (JsonProperty property in keyword.Value.EnumerateObject())
                    {
                        if (keyword.Name == "properties" && ++_properties > OpenAiProperties)
                        {
                            throw Limit(location, "object properties", OpenAiProperties);
                        }
                        AddStrings(location, property.Name.EnumerateRunes().Count());
                        CountSerialized(JsonPointer.Append(location, property.Name));
                    }
                    break;
                case "anyOf":
                    for (int index = 0; index < keyword.Value.GetArrayLength(); index++)
                    {
                        CountSerialized(JsonPointer.Append(location, index));
                    }
                    break;
                case "items":
                    CountSerialized(location);
                    break;
                case "enum":
                    CountEnum(keyword.Value, location);
                    break;
                case "const":
                    AddStrings(location, StringSize(keyword.Value));
                    break;
            }
        }
    }

    private void CountEnum(JsonElement values, string path)
    {
        int count = values.GetArrayLength();
        _enumValues += count;
        if (_enumValues > OpenAiEnumValues)
        {
            throw Limit(path, "total enum values", OpenAiEnumValues);
        }
        long strings = values.EnumerateArray().Sum(value => (long)StringSize(value));
        if (count > 250 && strings > OpenAiLargeEnumStrings)
        {
            throw Limit(path, "characters in an enum with more than 250 values", OpenAiLargeEnumStrings);
        }
        AddStrings(path, strings);
    }

    private void AddStrings(string path, long size)
    {
        _strings += size;
        if (_strings > OpenAiStrings)
        {
            throw Limit(path, "total characters in property names, definition names, enums and constants", OpenAiStrings);
        }
    }

    private void WalkGraph(string path, int nesting, int descent, int optional)
    {
        if (_active.TryGetValue(path, out var previous))
        {
            if (_anthropic || previous.Descent == descent || dialect == SchemaDialect.Gemini && previous.Optional == optional)
            {
                string reason = dialect == SchemaDialect.Gemini
                    ? "A reference cycle must pass through a non-required property."
                    : "This reference cycle is unsupported by the provider profile.";
                throw DialectRules.Unsupported(dialect, path, reason);
            }
            return;
        }
        if (++_visits > MaxGraphVisits || _active.Count == MaxGraphDepth)
        {
            throw DialectRules.Unsupported(dialect, path, $"Reference traversal exceeds {MaxGraphVisits} visits or {MaxGraphDepth} levels.");
        }

        _visited.Add(path);
        JsonElement schema = document[path];
        if (schema.ValueKind != JsonValueKind.Object)
        {
            return;
        }
        if (_openAi && schema.TryGetProperty("type", out JsonElement type) && IsContainer(type) && ++nesting > OpenAiDepth)
        {
            throw Limit(path, "levels of object and array nesting", OpenAiDepth);
        }

        _active.Add(path, (descent, optional));
        try
        {
            WalkChildren(schema, path, nesting, descent, optional);
        }
        finally
        {
            _active.Remove(path);
        }
    }

    private void WalkChildren(JsonElement schema, string path, int nesting, int descent, int optional)
    {
        foreach (JsonProperty keyword in schema.EnumerateObject())
        {
            string location = JsonPointer.Append(path, keyword.Name);
            switch (keyword.Name)
            {
                case "$ref":
                    WalkGraph(document.ReferenceTarget(location), nesting, descent, optional);
                    break;
                case "properties":
                    var required = DialectCompiler.Required(schema);
                    foreach (JsonProperty property in keyword.Value.EnumerateObject())
                    {
                        string child = JsonPointer.Append(location, property.Name);
                        bool isOptional = !required.Contains(property.Name);
                        if (_anthropic)
                        {
                            CheckParameter(child, isOptional);
                        }
                        WalkGraph(child, nesting, descent + 1, optional + (isOptional ? 1 : 0));
                    }
                    break;
                case "items" or "additionalProperties":
                    WalkGraph(location, nesting, descent + 1, optional);
                    break;
                case "anyOf" or "allOf" or "prefixItems":
                    int next = descent + (keyword.Name == "prefixItems" ? 1 : 0);
                    for (int index = 0; index < keyword.Value.GetArrayLength(); index++)
                    {
                        WalkGraph(JsonPointer.Append(location, index), nesting, next, optional);
                    }
                    break;
            }
        }
    }

    private void CheckParameter(string child, bool isOptional)
    {
        if (isOptional && ++_optionalParameters > AnthropicOptional)
        {
            throw Limit(child, "optional parameters", AnthropicOptional);
        }
        var seen = new HashSet<string>(StringComparer.Ordinal);
        while (seen.Add(child))
        {
            JsonElement schema = document[child];
            if (schema.TryGetProperty("anyOf", out _) ||
                schema.TryGetProperty("type", out JsonElement type) && type.ValueKind == JsonValueKind.Array)
            {
                if (++_unionParameters > AnthropicUnions)
                {
                    throw Limit(child, "parameters with union types", AnthropicUnions);
                }
                break;
            }
            if (!schema.TryGetProperty("$ref", out _))
            {
                break;
            }
            child = document.ReferenceTarget(JsonPointer.Append(child, "$ref"));
        }
    }

    private static bool IsContainer(JsonElement type) => type.ValueKind == JsonValueKind.Array
        ? type.EnumerateArray().Any(IsContainer)
        : type.ValueEquals("object") || type.ValueEquals("array");

    private static int StringSize(JsonElement value) =>
        value.ValueKind == JsonValueKind.String ? value.GetString()!.EnumerateRunes().Count() : 0;

    private NotSupportedException Limit(string path, string subject, int maximum) =>
        DialectRules.Unsupported(dialect, path, $"The schema exceeds the limit of {maximum} {subject}.");
}
