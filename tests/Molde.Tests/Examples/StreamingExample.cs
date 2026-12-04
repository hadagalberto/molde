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
