using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using System.Threading;
using Molde;

namespace Molde.Examples;

[MoldeSchema(typeof(ShelfJsonContext))]
public partial record ShelfCount([property: StringLength(3)] string Code, int Units);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(ShelfCount))]
internal sealed partial class ShelfJsonContext : JsonSerializerContext;

public static class GeneratorExample
{
    public static IAsyncEnumerable<Partial<ShelfCount>> ReadAsync(IAsyncEnumerable<string> deltas,
        CancellationToken cancellationToken = default) =>
        ShelfCount.MoldeContract.CreateStream().ReadAsync(deltas, cancellationToken);
}
