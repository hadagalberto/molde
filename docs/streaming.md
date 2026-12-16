# Streaming partial objects

Pass an `IAsyncEnumerable<string>` of text deltas to `MoldeStream<T>.ReadAsync`. The reader uses the supplied `JsonTypeInfo<T>` for the final value and exports its schema by default. Pass a `SchemaValidator` to use an explicit generic schema. Each enumeration has its own parser state.

```csharp
using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Molde;

namespace Molde.Examples;

public static class StreamingExample
{
    public static async Task<StockUpdate> ReadAsync(IAsyncEnumerable<string> deltas,
        Action<string> showLabel, CancellationToken cancellationToken = default)
    {
        var stream = new MoldeStream<StockUpdate>(StockJsonContext.Default.StockUpdate,
            options: new MoldeStreamOptions { AllowCodeFence = true });

        await foreach (var snapshot in stream.ReadAsync(deltas, cancellationToken))
        {
            if (snapshot.Doomed)
            {
                throw new JsonException(snapshot.Error.Message);
            }
            if (snapshot.IsFinal)
            {
                return snapshot.Value!;
            }
            if (snapshot.Value?.Label is { } label)
            {
                showLabel(label);
            }
        }

        throw new InvalidOperationException("The response ended without a result.");
    }
}

public sealed record StockUpdate(string Label, int Units);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(StockUpdate))]
internal sealed partial class StockJsonContext : JsonSerializerContext;
```

## Snapshots and completion

- A delta can yield one preview when it adds visible JSON. An open string grows as complete Unicode code points arrive, including escaped characters. An open container exposes its available values. Numbers appear after a delimiter or EOF settles their spelling, and literals appear when their whole token arrives.
- `Completed` lists cumulative JSON Pointers in completion order. A nested value precedes its enclosing object or array. The empty pointer identifies the root. Paths describe the input JSON, including members that a CLR contract may ignore. Chunking can group several completions into one snapshot. Their order, settled JSON values and final typed result are invariant under chunking. [RFC 6901](https://www.rfc-editor.org/rfc/rfc6901)
- `HasValue` indicates that the serializer materialized `Value`. It can be true for a JSON `null`. Preview metadata relaxes required members and constructor parameters when the resolver can recreate the contract. Provide `previewTypeInfo` for customized preview behavior. Missing members take their CLR or constructor defaults.
- `IsFinal` marks the terminal result. The completed root can appear in a preview while the reader waits for the closing fence or EOF. A successful terminal result follows EOF, when the reader has checked the framing and deserialized with the original metadata. `Doomed` marks a terminal failure and `Error` gives its reason. The reader stops requesting deltas and disposes the upstream enumerator before emitting that result. Caller cancellation and upstream exceptions propagate to the caller.

## When failure is reported

Early checks cover invalid JSON syntax, forbidden value types, unknown names under `additionalProperties: false`, string enum prefixes, and `maxLength`. They follow mandatory assertions reached through properties, pattern properties, array items, local `$ref` and `allOf`. At each input location they check shared assertions once. A length limit counts Unicode code points. An `integer` assertion allows a number prefix to continue until a delimiter or EOF determines whether its coefficient and exponent represent an integer. [RFC 8259](https://www.rfc-editor.org/rfc/rfc8259.txt), [JSON Schema validation](https://json-schema.org/draft/2020-12/json-schema-validation)

The root value is checked by the full schema validator as soon as it closes. A schema failure gives its instance and keyword pointers. Syntax, framing and CLR conversion failures use an empty keyword pointer. Duplicate decoded property names, unpaired surrogates and nesting deeper than 64 containers are rejected.

## Optional framing

All options default to `false`. `Diagnostics` records accepted wrappers with their offsets in UTF-16 code units from the start of the response.

| Option | Accepted input |
| --- | --- |
| `AllowCodeFence` | Three backticks and an optional case-insensitive `json` label. The opening and closing markers end their lines, and the final marker may end at EOF. LF and CRLF are accepted. |
| `AllowLeadingProse` | Once prose starts, the first `{`, `[` or enabled fence starts the payload. A bare scalar has to start at the first non-whitespace position, or appear inside an enabled fence. |
| `AllowTrailingProse` | After a whitespace separator, text starting with a letter can follow the payload or closing fence. A standalone `true`, `false` or `null` at the start of the suffix is treated as a second JSON value and rejected. |

## Known limitations

- Alternate and conditional branches, numeric bounds, dependent properties and other assertions beyond the listed early checks are decided when the root closes. `Doomed` can arrive at that point even if the invalidity was apparent sooner to a caller familiar with the schema.
- A converter, constructor or polymorphic contract can require more input before it can materialize a typed preview. Then `HasValue` can be false even when completed paths are available. Callbacks and converters may run for each snapshot. Exceptions from custom code other than `JsonException` and `NotSupportedException`, and schema evaluation exceptions such as a pattern timeout or exceeded work limit, propagate to the caller.
- The tokenizer performs linear work in input size. Schema evaluation and snapshot rendering add their own costs. Early property-pattern checks have a separate limit of 100,000 attempts per stream, including unsuccessful matches. Typed previews deserialize a projection of the available prefix, so requesting snapshots for many tiny deltas can make total materialization work quadratic. The payload is buffered in memory and this reader does not set a byte or character budget.
- Prose detection is heuristic. Brackets or inline backticks in leading prose can select a candidate earlier than intended. After trailing prose begins, its contents are ignored and can include arbitrary text. Enable wrapper tolerance only when that extraction policy fits the input.
