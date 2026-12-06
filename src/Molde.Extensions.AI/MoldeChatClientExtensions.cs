using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.AI;

namespace Molde.Extensions.AI;

/// <summary>Requests and validates structured responses from an <see cref="IChatClient"/>.</summary>
public static class MoldeChatClientExtensions
{
    /// <summary>Requests a typed response, optionally sending validation feedback in a bounded repair loop.</summary>
    [RequiresUnreferencedCode("Post-deserialization DataAnnotations validation uses reflection on response members.")]
    public static async Task<MoldeChatResult<T>> GetResponseAsync<T>(this IChatClient client, IEnumerable<ChatMessage> messages,
        JsonTypeInfo<T> typeInfo, ChatOptions? chatOptions = null, MoldeChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var session = new ChatSession<T>(client, messages, typeInfo, chatOptions, options, cancellationToken);
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var response = await client.GetResponseAsync(session.Messages, session.RequestOptions(), cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            var validation = ValidateText(session, response);
            cancellationToken.ThrowIfCancellationRequested();
            if (!session.Record(response, validation))
            {
                return session.Result(validation.Value);
            }
        }
    }

    /// <summary>Streams typed previews, starting fresh for each repair and ending with one final result.</summary>
    [RequiresUnreferencedCode("Post-deserialization DataAnnotations validation uses reflection on response members.")]
    public static async IAsyncEnumerable<MoldeChatUpdate<T>> GetStreamingResponseAsync<T>(this IChatClient client,
        IEnumerable<ChatMessage> messages, JsonTypeInfo<T> typeInfo, ChatOptions? chatOptions = null,
        MoldeChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var session = new ChatSession<T>(client, messages, typeInfo, chatOptions, options, cancellationToken);
        var previewInfo = new Lazy<JsonTypeInfo<T>>(() => MoldeStream<T>.CreatePreviewTypeInfo(typeInfo));
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var parser = new StreamParser(session.Schema.StreamDocument, options?.StreamOptions ?? new());
            var updates = new List<ChatResponseUpdate>();
            await foreach (var update in client.GetStreamingResponseAsync(session.Messages, session.RequestOptions(), cancellationToken)
                .WithCancellation(cancellationToken).ConfigureAwait(false))
            {
                cancellationToken.ThrowIfCancellationRequested();
                updates.Add(update);
                // Keep reading the provider's usage and finish reason after a JSON error.
                if (parser.Error is not null)
                {
                    continue;
                }
                int version = parser.Version;
                foreach (var text in update.Contents.OfType<TextContent>())
                {
                    parser.Append(text.Text.AsSpan(), cancellationToken);
                }
                if (parser.Error is null && parser.Version != version)
                {
                    var preview = Preview(parser, session.Schema, previewInfo);
                    cancellationToken.ThrowIfCancellationRequested();
                    yield return new(session.AttemptNumber, preview, null);
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            parser.Finish();
            ChatResponse response = updates.ToChatResponse();
            var validation = ChatSession<T>.CheckResponse(response) ?? (parser.Error is { } error
                ? session.Failure(error, wire: true, parser.Payload)
                : session.Validate(parser.Payload));
            cancellationToken.ThrowIfCancellationRequested();
            int attemptNumber = session.AttemptNumber;
            if (!session.Record(response, validation, parser.Diagnostics))
            {
                yield return new(attemptNumber, null, session.Result(validation.Value));
                yield break;
            }
        }
    }

    [RequiresUnreferencedCode("Post-deserialization DataAnnotations validation uses reflection on response members.")]
    private static AttemptValidation<T> ValidateText<T>(ChatSession<T> session, ChatResponse response)
    {
        if (ChatSession<T>.CheckResponse(response) is { } failure)
        {
            return failure;
        }
        JsonElement wire;
        try
        {
            wire = SchemaDocument.ParseJson(response.Text);
        }
        catch (JsonException exception)
        {
            return AttemptValidation<T>.Failed(new("", "", $"Invalid JSON. {exception.Message}", null, null));
        }
        return session.Validate(wire);
    }

    private static Partial<T> Preview<T>(StreamParser parser, CompiledSchema schema, Lazy<JsonTypeInfo<T>> previewInfo)
    {
        T? value = default;
        bool hasValue = false;
        try
        {
            JsonElement projection = parser.RootComplete ? parser.Payload : SchemaDocument.ParseJson(parser.GetJson()!);
            JsonElement payload = schema.DecodePreview(projection);
            if (payload.ValueKind != JsonValueKind.Undefined)
            {
                value = payload.Deserialize(previewInfo.Value);
                hasValue = true;
            }
        }
        catch (Exception error) when (error is JsonException or NotSupportedException)
        {
            // A converter may need a complete token to materialize the preview.
        }
        return new(value, hasValue, isFinal: false, parser.Completed, parser.Diagnostics, error: null);
    }
}
