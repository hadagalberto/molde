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
        payload = default;
        JsonElement decoded = SchemaDocument.ParseJson(instance);
        if (_wire is not null)
        {
            var evaluation = new SchemaEvaluation(_wire, _nullSentinels);
            var wireErrors = evaluation.Validate(decoded);
            if (wireErrors.Count != 0)
            {
                return wireErrors;
            }

            if (evaluation.OmittedProperties.Count != 0)
            {
                var buffer = new ArrayBufferWriter<byte>();
                var omissions = evaluation.OmittedProperties.ToHashSet(StringComparer.Ordinal);
                using (var writer = new Utf8JsonWriter(buffer))
                {
                    WritePayload(writer, decoded, "", omissions);
                }
                decoded = JsonElement.Parse(buffer.WrittenSpan);
            }
        }

        if (_wrapped)
        {
            decoded = decoded.GetProperty(DialectCompiler.WrapperProperty);
        }

        var errors = new SchemaEvaluation(_source).Validate(decoded);
        if (errors.Count == 0)
        {
            payload = decoded;
        }
        return errors;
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
