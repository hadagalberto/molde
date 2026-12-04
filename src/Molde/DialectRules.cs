using System.Text.Json;
using System.Text.RegularExpressions;

namespace Molde;

internal static partial class DialectRules
{
    public static bool IsAnthropic(SchemaDialect dialect) => dialect is SchemaDialect.Anthropic or SchemaDialect.AnthropicTool;

    public static bool IsAnnotation(string name) => name is "$schema" or "$comment" or "title" or "description" or
        "default" or "examples" or "readOnly" or "writeOnly" or "deprecated" or "format" or "contentEncoding" or "contentMediaType";

    public static bool AppliesToType(JsonProperty keyword, JsonElement type) => type.ValueKind switch
    {
        JsonValueKind.Array => type.EnumerateArray().Any(candidate => AppliesToType(keyword, candidate)),
        JsonValueKind.String => keyword.Name switch
        {
            "properties" or "required" or "additionalProperties" or "patternProperties" => type.ValueEquals("object"),
            "items" or "prefixItems" or "minItems" or "maxItems" => type.ValueEquals("array"),
            "minLength" or "maxLength" or "pattern" => type.ValueEquals("string"),
            "minimum" or "maximum" or "exclusiveMinimum" or "exclusiveMaximum" or "multipleOf" =>
                type.ValueEquals("integer") || type.ValueEquals("number"),
            _ => true,
        },
        _ => true,
    };

    public static bool Keep(SchemaDialect dialect, JsonElement schema, JsonProperty keyword)
    {
        string name = keyword.Name;
        if (name is "type" or "properties" or "required" or "items" or "anyOf" or "title" or "description")
        {
            return true;
        }
        if (name == "enum")
        {
            return keyword.Value.GetArrayLength() > 0 && keyword.Value.EnumerateArray().All(value => AcceptsLiteral(dialect, value));
        }
        if (name == "const")
        {
            return AcceptsLiteral(dialect, keyword.Value);
        }
        if (name == "format")
        {
            return KeepFormat(dialect, keyword.Value.GetString()!);
        }
        return dialect switch
        {
            SchemaDialect.OpenAIStrict => name is "minimum" or "maximum" or "exclusiveMinimum" or "exclusiveMaximum" or
                "multipleOf" or "minItems" or "maxItems" || name == "pattern" && PortablePattern().IsMatch(keyword.Value.GetString()!),
            SchemaDialect.Anthropic or SchemaDialect.AnthropicTool => name is "default" or "allOf" ||
                name == "minItems" && JsonDecimal.Parse(keyword.Value).CompareTo(JsonDecimal.FromCount(1)) <= 0 ||
                name == "pattern" && PortablePattern().IsMatch(keyword.Value.GetString()!),
            SchemaDialect.Gemini => name is "additionalProperties" or "prefixItems" or "minItems" or "maxItems" or "minimum" or "maximum",
            SchemaDialect.GeminiResponseSchema => name is "default" or "minItems" or "maxItems" or "minimum" or "maximum" ||
                name == "pattern" && PortablePattern().IsMatch(keyword.Value.GetString()!),
            SchemaDialect.Ollama => KeepOllama(schema, keyword),
            _ => false,
        };
    }

    private static bool KeepOllama(JsonElement schema, JsonProperty keyword) => keyword.Name switch
    {
        "additionalProperties" => true,
        "minItems" or "maxItems" or "minLength" or "maxLength" => keyword.Value.TryGetInt32(out _),
        "minimum" or "maximum" or "exclusiveMinimum" or "exclusiveMaximum" =>
            schema.TryGetProperty("type", out JsonElement type) && type.ValueKind == JsonValueKind.String && type.ValueEquals("integer") &&
            keyword.Value.TryGetInt32(out int bound) && bound is > int.MinValue and < int.MaxValue,
        "pattern" => IsAnchoredPattern(keyword.Value.GetString()!),
        _ => false,
    };

    private static bool IsAnchoredPattern(string pattern) =>
        pattern.StartsWith('^') && pattern.EndsWith('$') && PortablePattern().IsMatch(pattern);

    private static bool AcceptsLiteral(SchemaDialect dialect, JsonElement value) => dialect switch
    {
        SchemaDialect.Gemini => value.ValueKind is JsonValueKind.String or JsonValueKind.Number,
        SchemaDialect.GeminiResponseSchema => value.ValueKind == JsonValueKind.String,
        _ => value.ValueKind is JsonValueKind.String or JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False or JsonValueKind.Null,
    };

    private static bool KeepFormat(SchemaDialect dialect, string format)
    {
        bool common = format is "date-time" or "time" or "date" or "duration" or "email" or "hostname" or "ipv4" or "ipv6" or "uuid";
        return dialect switch
        {
            SchemaDialect.OpenAIStrict => common,
            SchemaDialect.Anthropic or SchemaDialect.AnthropicTool => common || format == "uri",
            SchemaDialect.Gemini or SchemaDialect.GeminiResponseSchema => format is "date-time" or "time" or "date" or "float" or "double" or "int32" or "int64" or "enum",
            _ => false,
        };
    }

    // Retain a portable subset of simple ASCII regex constructs. The original regex
    // remains a local assertion even when its syntax is outside this profile.
    [GeneratedRegex("""\A\^?(?:(?:[A-Za-z0-9_@ /:-]|\.|\[(?:[A-Za-z0-9_^@ /:\-]|\\[dDsSwW.\-])+\]|\\[dDsSwW.\-])(?:[+*?]|\{[0-9]{1,2}(?:,[0-9]{0,2})?\})?)+\$?\z""",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex PortablePattern();

    public static NotSupportedException Unsupported(SchemaDialect dialect, string path, string reason) =>
        new($"{dialect} schema at '{path}'. {reason}");
}
