using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.AI;

namespace Molde.Extensions.AI;

internal sealed class ChatSession<T>
{
    private readonly ChatMessage[] _prompt;
    private readonly ChatOptions? _chatOptions;
    private readonly ChatResponseFormat _format;
    private readonly int _maxRepairs;
    private readonly JsonTypeInfo<T> _typeInfo;
    private readonly List<MoldeChatAttempt> _attempts = [];
    private UsageDetails? _usage;

    public ChatSession(IChatClient client, IEnumerable<ChatMessage> messages, JsonTypeInfo<T> typeInfo,
        ChatOptions? chatOptions, MoldeChatOptions? options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(messages);
        ArgumentNullException.ThrowIfNull(typeInfo);
        cancellationToken.ThrowIfCancellationRequested();
        _prompt = messages.ToArray();
        Messages = _prompt;
        _chatOptions = chatOptions;
        _maxRepairs = options?.MaxRepairAttempts ?? 0;
        _typeInfo = typeInfo;
        SchemaDialect dialect = options?.Dialect ?? SelectDialect(client.GetService<ChatClientMetadata>()?.ProviderName);
        Schema = SchemaExporter.ExportForDialect(typeInfo, dialect);
        _format = ChatResponseFormat.ForJsonSchema(Schema.Schema, "molde_response");
    }

    public IEnumerable<ChatMessage> Messages { get; private set; }
    public CompiledSchema Schema { get; }
    public int AttemptNumber => _attempts.Count + 1;

    public ChatOptions RequestOptions()
    {
        ChatOptions request = _chatOptions?.Clone() ?? new();
        request.ResponseFormat = _format;
        if (Schema.Dialect == SchemaDialect.OpenAIStrict)
        {
            // The Microsoft OpenAI adapter reads this flag separately from the schema.
            (request.AdditionalProperties ??= new())["strict"] = true;
        }
        return request;
    }

    public static AttemptValidation<T>? CheckResponse(ChatResponse response)
    {
        if (response.FinishReason is { } reason && reason != ChatFinishReason.Stop ||
            response.Messages.Any(message => message.Contents.Any(content => content is FunctionCallContent or ErrorContent)))
        {
            return AttemptValidation<T>.Failed(new("", "", "The provider ended the request without a complete structured response.",
                null, null), repairable: false);
        }

        var textMessages = response.Messages.Where(message => message.Text.Length != 0).ToArray();
        if (textMessages is not [{ Role: var role }] || role != ChatRole.Assistant)
        {
            return AttemptValidation<T>.Failed(new("", "", "Expected one text response from the assistant.", null, null));
        }
        return null;
    }

    [RequiresUnreferencedCode("Post-deserialization DataAnnotations validation uses reflection on response members.")]
    public AttemptValidation<T> Validate(JsonElement wire)
    {
        var errors = Schema.Validate(wire, out JsonElement payload, out bool wireFailure);
        if (errors.Count != 0)
        {
            return new(default, Array.AsReadOnly(errors.Select(error => Describe(error, wireFailure, wireFailure ? wire : payload)).ToArray()));
        }

        T? value;
        try
        {
            value = payload.Deserialize(_typeInfo);
        }
        catch (Exception error) when (error is JsonException or NotSupportedException)
        {
            return AttemptValidation<T>.Failed(new("", "", $"Could not deserialize the JSON payload. {error.Message}", null, null));
        }

        var annotationErrors = TypedValidation.Validate(value, _typeInfo, payload);
        return new(annotationErrors.Count == 0 ? value : default, annotationErrors);
    }

    public AttemptValidation<T> Failure(ValidationError error, bool wire, JsonElement instance) =>
        AttemptValidation<T>.Failed(Describe(error, wire, instance));

    public bool Record(ChatResponse response, AttemptValidation<T> validation, IReadOnlyList<StreamDiagnostic>? diagnostics = null)
    {
        _attempts.Add(new(response, validation.Errors, diagnostics ?? []));
        if (response.Usage is { } usage)
        {
            (_usage ??= new()).Add(usage);
        }
        if (validation.Errors.Count == 0 || !validation.Repairable || _attempts.Count > _maxRepairs)
        {
            return false;
        }
        Messages = [.. _prompt, new ChatMessage(ChatRole.User, RepairMessage(validation.Errors))];
        return true;
    }

    public MoldeChatResult<T> Result(T? value) => new(Schema, value, _attempts.AsReadOnly(), _usage);

    private MoldeChatError Describe(ValidationError error, bool wire, JsonElement instance)
    {
        string path = wire ? Schema.PayloadPath(error.InstanceLocation) : error.InstanceLocation;
        var (member, declared) = TypedValidation.MapPath(_typeInfo, wire ? Schema.Unwrap(instance) : instance, path);
        JsonElement assertion = TypedValidation.ResolvePointer((wire ? Schema.StreamDocument : Schema.SourceDocument)[""], error.KeywordLocation);
        string keyword = error.KeywordLocation.Split('/')[^1];
        string? check = keyword.Length is > 0 and <= 64 ? JsonEncodedText.Encode(keyword).ToString() : null;
        if (check is not null && assertion.ValueKind != JsonValueKind.Undefined && assertion.GetRawText() is { Length: <= 256 } constraint)
        {
            check += $" {constraint}";
        }
        return new(error.InstanceLocation, error.KeywordLocation, error.Message, member, declared ? error.InstanceLocation : null, check);
    }

    private static string RepairMessage(IReadOnlyList<MoldeChatError> errors)
    {
        var message = new StringBuilder("Return one corrected JSON value matching the response schema.");
        foreach (var error in errors.Take(8))
        {
            string location = error.RepairLocation ?? "";
            if (location.Length > 256)
            {
                location = "";
            }
            message.Append("\nCheck \"").Append(JsonEncodedText.Encode(location)).Append("\" against ")
                .Append(error.RepairCheck ?? "the JSON response contract").Append('.');
        }
        return message.ToString();
    }

    // ProviderName follows the OpenTelemetry gen_ai.provider.name values where possible
    // (openai, azure.ai.openai, anthropic, gcp.gemini, gcp.gen_ai, gcp.vertex_ai).
    private static SchemaDialect SelectDialect(string? provider) => provider?.ToUpperInvariant() switch
    {
        "OPENAI" or "AZURE.AI.OPENAI" or "AZUREOPENAI" or "AZURE OPENAI" or "AZURE-OPENAI" or "AZURE_OPENAI" => SchemaDialect.OpenAIStrict,
        "ANTHROPIC" => SchemaDialect.Anthropic,
        "GCP.GEMINI" or "GCP.GEN_AI" or "GCP.VERTEX_AI" or "GEMINI" or "GOOGLE" or "GOOGLE-GEMINI" or "GOOGLEAI" or "VERTEXAI" => SchemaDialect.Gemini,
        "OLLAMA" => SchemaDialect.Ollama,
        _ => SchemaDialect.Generic,
    };
}

internal sealed record AttemptValidation<T>(T? Value, IReadOnlyList<MoldeChatError> Errors, bool Repairable = true)
{
    public static AttemptValidation<T> Failed(MoldeChatError error, bool repairable = true) =>
        new(default, Array.AsReadOnly(new[] { error }), repairable);
}
