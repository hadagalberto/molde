using System.Buffers;
using System.Text.Json;

namespace Molde;

/// <summary>A provider schema and the original assertions used to validate its responses.</summary>
public sealed class CompiledSchema
{
    private readonly SchemaDocument _source;
    private readonly SchemaDocument? _wire;
    private readonly IReadOnlySet<string>? _nullSentinels;
    private readonly bool _wrapped;

    internal CompiledSchema(SchemaDialect dialect, JsonElement schema, SchemaDocument source,
        IReadOnlyList<SchemaTransform>? transforms = null, SchemaDocument? wire = null,
        IReadOnlySet<string>? nullSentinels = null, bool wrapped = false)
    {
        Dialect = dialect;
        Schema = schema;
        Transforms = transforms ?? Array.Empty<SchemaTransform>();
        _source = source;
        _wire = wire;
        _nullSentinels = nullSentinels;
        _wrapped = wrapped;
    }

    /// <summary>The dialect of the immutable provider schema.</summary>
    public SchemaDialect Dialect { get; }
    /// <summary>The schema value to place in the provider's request.</summary>
    public JsonElement Schema { get; }
    /// <summary>The transformations made during compilation, in application order.</summary>
    public IReadOnlyList<SchemaTransform> Transforms { get; }

    /// <summary>Validates provider output against the original assertions, including deferred constraints.</summary>
    public IReadOnlyList<ValidationError> Validate(string instance) => Validate(instance, out _);

    /// <summary>Validates provider output and returns the decoded payload on success.</summary>
    /// <remarks>On failure, the payload is undefined. Wire errors use response pointers and source errors use payload pointers.</remarks>
    public IReadOnlyList<ValidationError> Validate(string instance, out JsonElement payload)
    {
        ArgumentNullException.ThrowIfNull(instance);
        var errors = Validate(SchemaDocument.ParseJson(instance), out payload, out _);
        if (errors.Count != 0)
        {
            payload = default;
        }
        return errors;
    }

    internal SchemaDocument StreamDocument => _wire ?? _source;
    internal SchemaDocument SourceDocument => _source;

    internal IReadOnlyList<ValidationError> Validate(JsonElement instance, out JsonElement payload, out bool wireFailure)
    {
        payload = default;
        wireFailure = false;
        JsonElement decoded = instance;
        if (_wire is not null)
        {
            var evaluation = new SchemaEvaluation(_wire, _nullSentinels);
            var wireErrors = evaluation.Validate(instance);
            if (wireErrors.Count != 0)
            {
                wireFailure = true;
                return wireErrors;
            }
            decoded = RemoveOmissions(instance, evaluation.OmittedProperties);
        }

        decoded = Unwrap(decoded);
        var errors = new SchemaEvaluation(_source).Validate(decoded);
        payload = decoded;
        return errors;
    }

    internal string PayloadPath(string wirePath)
    {
        const string envelope = "/" + DialectCompiler.WrapperProperty;
        return _wrapped && (wirePath == envelope || wirePath.StartsWith(envelope + "/", StringComparison.Ordinal))
            ? wirePath[envelope.Length..] : wirePath;
    }

    internal JsonElement Unwrap(JsonElement value)
    {
        if (_wrapped)
        {
            return value.ValueKind == JsonValueKind.Object && value.TryGetProperty(DialectCompiler.WrapperProperty, out var member)
                ? member : default;
        }
        return value;
    }

    internal JsonElement DecodePreview(JsonElement instance)
    {
        if (_wire is not null && _nullSentinels is { Count: > 0 })
        {
            // A preview can omit required members that have not arrived. Only
            // use omissions that the evaluator can attribute to this projection.
            var evaluation = new SchemaEvaluation(_wire, _nullSentinels);
            evaluation.Validate(instance);
            instance = RemoveOmissions(instance, evaluation.OmittedProperties);
        }
        return Unwrap(instance);
    }

    private static JsonElement RemoveOmissions(JsonElement instance, IReadOnlyList<string> omittedProperties)
    {
        if (omittedProperties.Count == 0)
        {
            return instance;
        }
        var buffer = new ArrayBufferWriter<byte>();
        var omissions = omittedProperties.ToHashSet(StringComparer.Ordinal);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            WritePayload(writer, instance, "", omissions);
        }
        return JsonElement.Parse(buffer.WrittenSpan);
    }

    private static void WritePayload(Utf8JsonWriter writer, JsonElement value, string path, HashSet<string> omissions)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (JsonProperty property in value.EnumerateObject())
                {
                    string childPath = JsonPointer.Append(path, property.Name);
                    if (!omissions.Contains(childPath))
                    {
                        writer.WritePropertyName(property.Name);
                        WritePayload(writer, property.Value, childPath, omissions);
                    }
                }
                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                int index = 0;
                foreach (JsonElement item in value.EnumerateArray())
                {
                    WritePayload(writer, item, JsonPointer.Append(path, index++), omissions);
                }
                writer.WriteEndArray();
                break;
            default:
                value.WriteTo(writer);
                break;
        }
    }
}
