using System.Collections.Generic;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;

namespace Molde.Tests;

internal enum GeneratedStockState
{
    InStock,
    [JsonStringEnumMemberName("out-of-stock")]
    OutOfStock,
}

[MoldeSchema(typeof(GeneratorJsonContext))]
internal sealed partial class GeneratedStock
{
    /// <summary>Shelf &lt;code&gt;.</summary>
    [JsonPropertyName("shelf/code"), StringLength(3, MinimumLength = 1)]
    public required string Code { get; init; }

    [Description("Available units."), Range(0, 9)]
    public required int Units { get; init; }

    public GeneratedStockState? State { get; init; }
    public List<string>? Tags { get; init; }
    public Dictionary<string, int>? Bins { get; init; }
}

/// <summary>A recursive stock location.</summary>
[MoldeSchema(typeof(GeneratorJsonContext))]
internal sealed partial record GeneratedNode(int Id, GeneratedNode? Child);

[MoldeSchema(typeof(GeneratorJsonContext))]
internal sealed partial record GeneratedEnvelope(GeneratedEntry Entry);

[MoldeSchema(typeof(GeneratorJsonContext))]
internal sealed partial record GeneratedMarker(char Symbol, char? Alternate);

[MoldeSchema(typeof(GeneratorJsonContext))]
internal sealed partial record GeneratedPatternMarker([property: RegularExpression(".*")] char Symbol);

[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(GeneratedBatch), "batch")]
[JsonDerivedType(typeof(GeneratedBin), 7)]
internal abstract record GeneratedEntry;

internal sealed record GeneratedBatch(int Units) : GeneratedEntry;
internal sealed record GeneratedBin(string Code) : GeneratedEntry;

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UseStringEnumConverter = true, RespectRequiredConstructorParameters = true,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(GeneratedStock))]
[JsonSerializable(typeof(GeneratedNode))]
[JsonSerializable(typeof(GeneratedEnvelope))]
[JsonSerializable(typeof(GeneratedMarker))]
[JsonSerializable(typeof(GeneratedPatternMarker))]
internal sealed partial class GeneratorJsonContext : JsonSerializerContext;
