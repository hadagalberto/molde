using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Molde;

/// <summary>Reads typed snapshots from a stream of JSON text deltas.</summary>
[SuppressMessage("Naming", "CA1711:Identifiers should not have incorrect suffix", Justification = "The public name is specified by the streaming API contract.")]
public sealed class MoldeStream<T>
{
    private readonly JsonTypeInfo<T> _typeInfo;
    private readonly Lazy<JsonTypeInfo<T>> _previewTypeInfo;
    private readonly SchemaValidator _schema;
    private readonly MoldeStreamOptions _options;

    /// <summary>Creates a reader using the supplied serializer contract and optional schema and preview contracts.</summary>
    /// <remarks>If no schema is supplied, it is exported from <paramref name="typeInfo"/>. The default preview
    /// contract relaxes required members when the serializer's resolver can recreate the supplied contract.</remarks>
    public MoldeStream(JsonTypeInfo<T> typeInfo, SchemaValidator? schema = null, MoldeStreamOptions? options = null,
        JsonTypeInfo<T>? previewTypeInfo = null)
    {
        ArgumentNullException.ThrowIfNull(typeInfo);
        _typeInfo = typeInfo;
        _previewTypeInfo = new(() => previewTypeInfo ?? CreatePreviewTypeInfo(typeInfo));
        _schema = schema ?? SchemaValidator.Parse(SchemaExporter.Export(typeInfo).ToJsonString());
        _options = options ?? new MoldeStreamOptions();
    }

    /// <summary>Reads a fresh stream, yielding changed previews and one terminal result.</summary>
    /// <remarks>A doomed result ends enumeration and disposes the input. Cancellation and upstream exceptions propagate.</remarks>
    public async IAsyncEnumerable<Partial<T>> ReadAsync(IAsyncEnumerable<string> deltas,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(deltas);
        var parser = new StreamParser(_schema, _options);
        cancellationToken.ThrowIfCancellationRequested();
        await foreach (string delta in deltas.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            ArgumentNullException.ThrowIfNull(delta);
            int priorVersion = parser.Version;
            parser.Append(delta.AsSpan(), cancellationToken);

            if (parser.Error is not null)
            {
                break;
            }
            if (parser.Version != priorVersion)
            {
                var preview = Preview(parser);
                cancellationToken.ThrowIfCancellationRequested();
                yield return preview;
            }
            cancellationToken.ThrowIfCancellationRequested();
        }

        cancellationToken.ThrowIfCancellationRequested();
        parser.Finish();
        var result = Final(parser);
        cancellationToken.ThrowIfCancellationRequested();
        yield return result;
    }

    private Partial<T> Preview(StreamParser parser)
    {
        try
        {
            T? value = parser.RootComplete
                ? JsonSerializer.Deserialize(parser.Payload, _typeInfo)
                : JsonSerializer.Deserialize(parser.GetJson()!, _previewTypeInfo.Value);
            return Snapshot(parser, value, hasValue: true, isFinal: false);
        }
        catch (Exception error) when (error is JsonException or NotSupportedException)
        {
            // A converter (for example a string enum or polymorphic converter)
            // may need more input before it can materialize the preview.
            return Snapshot(parser, default, hasValue: false, isFinal: false);
        }
    }

    private Partial<T> Final(StreamParser parser)
    {
        if (parser.Error is { } error)
        {
            return Snapshot(parser, default, hasValue: false, isFinal: true, error);
        }

        try
        {
            return Snapshot(parser, JsonSerializer.Deserialize(parser.Payload, _typeInfo), hasValue: true, isFinal: true);
        }
        catch (Exception exception) when (exception is JsonException or NotSupportedException)
        {
            var failure = new ValidationError("", "", $"Could not deserialize the JSON payload. {exception.Message}");
            return Snapshot(parser, default, hasValue: false, isFinal: true, failure);
        }
    }

    private static Partial<T> Snapshot(StreamParser parser, T? value, bool hasValue, bool isFinal, ValidationError? error = null) =>
        new(value, hasValue, isFinal, parser.Completed, parser.Diagnostics, error);

    internal static JsonTypeInfo<T> CreatePreviewTypeInfo(JsonTypeInfo<T> typeInfo)
    {
        if (typeInfo.OriginatingResolver is null || typeInfo.Options.TypeInfoResolver is not { } resolver)
        {
            return typeInfo;
        }

        var options = new JsonSerializerOptions(typeInfo.Options) { RespectRequiredConstructorParameters = false };
        options.TypeInfoResolver = resolver.WithAddedModifier(metadata =>
        {
            if (ReferenceEquals(metadata.Options, options) && !metadata.IsReadOnly && metadata.Kind == JsonTypeInfoKind.Object)
            {
                foreach (JsonPropertyInfo property in metadata.Properties)
                {
                    property.IsRequired = false;
                }
            }
        });
        options.MakeReadOnly();
        return (JsonTypeInfo<T>)options.GetTypeInfo(typeof(T));
    }
}
