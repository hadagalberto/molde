# Structured chat and repair

Import `Molde.Extensions.AI` and pass an `IChatClient`, the chat messages, and the same `JsonTypeInfo<T>` you use for deserialization. The metadata argument distinguishes these helpers from the built-in Microsoft.Extensions.AI structured-output extensions.

```csharp
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.AI;
using Molde.Extensions.AI;

namespace Molde.Examples;

public static class ChatExample
{
    private static readonly JsonSerializerOptions Serializer = new(JsonSerializerOptions.Default)
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        RespectRequiredConstructorParameters = true,
    };

    public static Task<MoldeChatResult<StockCount>> ReadAsync(IChatClient client, CancellationToken cancellationToken)
    {
        var contract = (JsonTypeInfo<StockCount>)Serializer.GetTypeInfo(typeof(StockCount));
        ChatMessage[] messages = [new(ChatRole.User, "Return the stock count for shelf A7.")];
        return client.GetResponseAsync(messages, contract,
            options: new MoldeChatOptions { MaxRepairAttempts = 1 }, cancellationToken: cancellationToken);
    }
}

public readonly record struct StockCount(int Units);
```

## Dialects and SDKs

Molde picks a dialect from `ChatClientMetadata.ProviderName` and passes the schema in `ChatResponseFormat.ForJsonSchema`. Name matching is case-insensitive and includes the OpenTelemetry `gen_ai.provider.name` values that Microsoft.Extensions.AI adapters report. `openai`, `azure.ai.openai` and other OpenAI and Azure OpenAI names select `OpenAIStrict`, `anthropic` selects `Anthropic`, `gcp.gemini`, `gcp.gen_ai`, `gcp.vertex_ai`, Google and Gemini select `Gemini`, and Ollama selects `Ollama`. An absent or unrecognized name selects `Generic`. Set `MoldeChatOptions.Dialect` to override the choice, for example when a Gemini adapter uses `responseSchema`. [ChatClientMetadata.ProviderName](https://learn.microsoft.com/dotnet/api/microsoft.extensions.ai.chatclientmetadata.providername), [OpenTelemetry provider names](https://github.com/open-telemetry/semantic-conventions/blob/main/docs/registry/attributes/gen-ai.md#gen-ai-provider-name)

SDK adapters can transform the schema further when they serialize the chat options. Molde keeps the original assertions for local validation. Loopback tests verify the entire JSON body sent by the official OpenAI and Anthropic SDKs for regular and streaming requests, including strict tools. Live model compatibility depends on the SDK and model. See the [OpenAI structured outputs guide](https://developers.openai.com/api/docs/guides/structured-outputs?api-mode=chat) and the [Claude structured outputs guide](https://platform.claude.com/docs/en/build-with-claude/structured-outputs).

The library depends on `Microsoft.Extensions.AI.Abstractions` for the chat and function contracts. The tests use `Microsoft.Extensions.AI.OpenAI` to exercise its adapter for the official `OpenAI` SDK. The official `Anthropic` SDK includes its own adapter. Versions are pinned centrally.

## Response handling

- Check `Success` before reading `Value`. A successful result contains an explicit JSON null only when `T` admits null, such as `int?`. A class or record root rejects null. `Attempts` contains every response, validation error and accepted framing diagnostic.
- Molde checks the response against the provider wire contract where available, decodes it, checks the original assertions, deserializes, and then applies DataAnnotations, including object and public property validation on converter-backed CLR values. Errors provide JSON Pointers and CLR member paths where the serializer contract can map them.
- `MaxRepairAttempts` defaults to zero. A repair starts with the original conversation and includes one feedback message from the last failure. Feedback uses up to eight failed checks with schema information and recognized paths. Raw response text and model-chosen property names are excluded from feedback. Provider refusals and incomplete finishes end the exchange. Transport errors and cancellation propagate. Usage sums the counts reported across attempts, leaving a count unknown if no attempt reported it.
- `GetStreamingResponseAsync` yields provisional `Snapshot` values with completed wire paths. `AttemptNumber` increases when a repair restarts streaming. The final update contains `Result`, the verdict for the exchange. After an early JSON error the helper stops parsing that attempt and continues reading to collect the finish reason and usage. Set `MoldeChatOptions.StreamOptions` to opt into [framing wrappers](streaming.md).

## Tools

`CompileParameterSchema` adapts the parameter schema from an existing `AIFunction`. `WithMoldeSchema` returns an invokable function suitable for `ChatOptions.Tools`. It validates arguments, decodes OpenAI omission sentinels, and forwards valid arguments to the original binding. It reports malformed Unicode in argument names, direct string and character arguments, and JSON elements as a `JsonException`. Anthropic uses its strict tool input dialect here. The OpenAI adapter also reads the request-level strict flag for tools without their own override.

## Known limitations

DataAnnotations uses reflection, so the typed helpers carry a trimming warning even with supplied serializer metadata. CLR path mapping can be incomplete for custom converters, computed or ignored members, nonstandard dictionary key conversions, and errors without a location. Custom validators and getters execute application code. The tool wrapper can only validate the arguments it receives, and duplicate keys already collapsed by an SDK cannot be recovered. Applications make their own authorization decisions for tool invocation.

Streaming previews may be unavailable until a converter or union branch has enough input. Attempts retain response bodies, and the repair limit bounds the number of requests. Shape validation and restricted repair feedback do not establish factual correctness or general protection against prompt injection.
