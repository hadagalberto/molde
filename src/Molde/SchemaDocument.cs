using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Molde;

internal sealed class SchemaDocument
{
    internal const string Dialect = "https://json-schema.org/draft/2020-12/schema";
    private static readonly JsonDocumentOptions JsonOptions = new() { AllowDuplicateProperties = false };
    private readonly Dictionary<string, JsonElement> _schemas = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _references = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Regex> _patterns = new(StringComparer.Ordinal);

    public SchemaDocument(string schema) : this(ParseJson(schema))
    {
    }

    public SchemaDocument(JsonElement schema)
    {
        Index(schema, "");
        foreach ((string path, string target) in _references)
        {
            if (!_schemas.ContainsKey(target))
            {
                throw Invalid(path, $"Reference target '{target}' is not a schema location in this document.");
            }
        }
    }

    public JsonElement this[string location] => _schemas[location];

    public string ReferenceTarget(string location) => _references[location];

    public bool MatchPattern(string location, string value)
    {
        try
        {
            return _patterns[location].IsMatch(value);
        }
        catch (RegexMatchTimeoutException error)
        {
            throw new InvalidOperationException($"Pattern evaluation timed out at '{location}'.", error);
        }
    }

    public static JsonElement ParseJson(string json)
    {
        try
        {
            JsonElement result = JsonElement.Parse(json, JsonOptions);
            // Raw UTF-16 is checked during transcoding, but escaped string
            // values are decoded lazily. Check them even in unconstrained data.
            if (json.Contains("\\u", StringComparison.Ordinal))
            {
                CheckStringValues(result);
            }
            return result;
        }
        catch (Exception error) when (error is InvalidOperationException ||
            error is ArgumentException { InnerException: EncoderFallbackException })
        {
            throw new JsonException("JSON text contains an invalid Unicode sequence.", error);
        }
    }

    private static void CheckStringValues(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                _ = element.GetString();
                break;
            case JsonValueKind.Object:
                foreach (JsonProperty property in element.EnumerateObject())
                {
                    // Duplicate-name detection already decodes names.
                    CheckStringValues(property.Value);
                }
                break;
            case JsonValueKind.Array:
                foreach (JsonElement item in element.EnumerateArray())
                {
                    CheckStringValues(item);
                }
                break;
        }
    }

    private void Index(JsonElement schema, string path)
    {
        Ensure(schema.ValueKind is JsonValueKind.Object or JsonValueKind.True or JsonValueKind.False,
            path, "Expected a boolean or object schema.");
        _schemas.Add(path, schema);
        if (schema.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        foreach (JsonProperty keyword in schema.EnumerateObject())
        {
            IndexKeyword(keyword.Name, keyword.Value, JsonPointer.Append(path, keyword.Name));
        }
    }

    private void IndexKeyword(string name, JsonElement value, string path)
    {
        switch (name)
        {
            case "$defs" or "properties" or "patternProperties" or "dependentSchemas":
                RequireKind(value, JsonValueKind.Object, path);
                foreach (JsonProperty property in value.EnumerateObject())
                {
                    string childPath = JsonPointer.Append(path, property.Name);
                    if (name == "patternProperties")
                    {
                        AddPattern(childPath, property.Name);
                    }
                    Index(property.Value, childPath);
                }
                break;
            case "allOf" or "anyOf" or "oneOf" or "prefixItems":
                RequireKind(value, JsonValueKind.Array, path);
                Ensure(value.GetArrayLength() > 0, path, "Expected at least one schema.");
                int index = 0;
                foreach (JsonElement child in value.EnumerateArray())
                {
                    Index(child, JsonPointer.Append(path, index++));
                }
                break;
            case "additionalProperties" or "propertyNames" or "items" or "contains" or "not" or "if" or "then" or "else":
                Index(value, path);
                break;
            case "$schema":
                RequireKind(value, JsonValueKind.String, path);
                if (!value.ValueEquals(Dialect) && !value.ValueEquals(Dialect + "#"))
                {
                    throw Unsupported(path, "Expected the draft 2020-12 dialect.");
                }
                break;
            case "$ref":
                AddReference(path, value);
                break;
            case "type":
                if (value.ValueKind == JsonValueKind.Array)
                {
                    Ensure(value.GetArrayLength() > 0, path, "Expected at least one type.");
                    CheckStrings(value, path, checkTypeNames: true);
                }
                else
                {
                    CheckType(value, path);
                }
                break;
            case "enum" or "examples":
                RequireKind(value, JsonValueKind.Array, path);
                break;
            case "required":
                CheckStrings(value, path);
                break;
            case "dependentRequired":
                RequireKind(value, JsonValueKind.Object, path);
                foreach (JsonProperty property in value.EnumerateObject())
                {
                    CheckStrings(property.Value, JsonPointer.Append(path, property.Name));
                }
                break;
            case "maximum" or "minimum" or "exclusiveMaximum" or "exclusiveMinimum" or "multipleOf":
                RequireKind(value, JsonValueKind.Number, path);
                Ensure(name != "multipleOf" || JsonDecimal.Parse(value).Sign > 0, path, "Expected a positive number.");
                break;
            case "maxLength" or "minLength" or "maxItems" or "minItems" or "maxProperties" or "minProperties" or
                "maxContains" or "minContains":
                RequireKind(value, JsonValueKind.Number, path);
                JsonDecimal count = JsonDecimal.Parse(value);
                Ensure(count.Sign >= 0 && count.IsInteger, path, "Expected a non-negative integer.");
                break;
            case "pattern":
                RequireKind(value, JsonValueKind.String, path);
                AddPattern(path, value.GetString()!);
                break;
            case "title" or "description" or "$comment" or "format" or "contentEncoding" or "contentMediaType":
                RequireKind(value, JsonValueKind.String, path);
                break;
            case "uniqueItems" or "readOnly" or "writeOnly" or "deprecated":
                Ensure(value.ValueKind is JsonValueKind.True or JsonValueKind.False, path, "Expected a boolean.");
                break;
            case "const" or "default":
                break;
            default:
                throw Unsupported(path, $"Unsupported keyword '{name}'.");
        }
    }

    private void AddReference(string path, JsonElement value)
    {
        RequireKind(value, JsonValueKind.String, path);
        string reference = value.GetString()!;
        if (!reference.StartsWith('#'))
        {
            throw Unsupported(path, "Only document-local JSON Pointer references are supported.");
        }

        string pointer;
        try
        {
            pointer = JsonPointer.FromFragment(reference[1..]);
        }
        catch (ArgumentException error)
        {
            throw Invalid(path, error.Message, error);
        }

        if (pointer.Length != 0 && !pointer.StartsWith('/'))
        {
            throw Unsupported(path, "Anchor references are outside the supported subset.");
        }

        _references.Add(path, pointer);
    }

    private void AddPattern(string path, string pattern)
    {
        try
        {
            _patterns.Add(path, SchemaPattern.Compile(pattern));
        }
        catch (ArgumentException error)
        {
            throw Invalid(path, "Invalid regular expression.", error);
        }
    }

    private static void CheckType(JsonElement type, string path)
    {
        RequireKind(type, JsonValueKind.String, path);
        Ensure(type.GetString() is "null" or "boolean" or "object" or "array" or "number" or "string" or "integer",
            path, "Unknown JSON Schema type.");
    }

    private static void CheckStrings(JsonElement value, string path, bool checkTypeNames = false)
    {
        RequireKind(value, JsonValueKind.Array, path);
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (JsonElement item in value.EnumerateArray())
        {
            RequireKind(item, JsonValueKind.String, path);
            if (checkTypeNames)
            {
                CheckType(item, path);
            }
            Ensure(names.Add(item.GetString()!), path, "Expected distinct strings.");
        }
    }

    private static void RequireKind(JsonElement value, JsonValueKind kind, string path) =>
        Ensure(value.ValueKind == kind, path, $"Expected {kind.ToString().ToLowerInvariant()}.");

    private static void Ensure(bool condition, string path, string message)
    {
        if (!condition)
        {
            throw Invalid(path, message);
        }
    }

    private static ArgumentException Invalid(string path, string message, Exception? inner = null) =>
        new($"Invalid schema at '{path}'. {message}", inner);

    private static NotSupportedException Unsupported(string path, string message) =>
        new($"Schema location '{path}'. {message}");
}
