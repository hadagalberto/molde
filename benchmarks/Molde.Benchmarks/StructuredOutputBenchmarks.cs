using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using BenchmarkDotNet.Attributes;

namespace Molde.Benchmarks;

[MemoryDiagnoser]
public class StructuredOutputBenchmarks
{
    private const int Rows = 128;
    private const int DeltaSize = 1024;
    private string _json = "";
    private string[] _deltas = [];
    private SchemaValidator _validator = null!;
    private MoldeStream<StockRow[]> _reader = null!;
    private JsonTypeInfo<StockRow[]> _contract = null!;

    [GlobalSetup]
    public void SetUp()
    {
        string[] rows = Enumerable.Range(0, Rows).Select(index =>
            string.Create(CultureInfo.InvariantCulture, $$"""{"code":"A{{index:D3}}","units":123,"label":"Synthetic stock entry for shelf A7"}""")).ToArray();
        _json = "[" + string.Join(',', rows) + "]";
        _deltas = Enumerable.Range(0, (_json.Length + DeltaSize - 1) / DeltaSize)
            .Select(index => _json.Substring(index * DeltaSize, Math.Min(DeltaSize, _json.Length - index * DeltaSize))).ToArray();
        _contract = BenchmarkJsonContext.Default.StockRowArray;
        _validator = SchemaValidator.Parse(SchemaExporter.Export(_contract).ToJsonString());
        _reader = new MoldeStream<StockRow[]>(_contract, _validator);
    }

    [Benchmark]
    public JsonObject ExportSchema() => SchemaExporter.Export(_contract);

    [Benchmark]
    public IReadOnlyList<ValidationError> Validate() => _validator.Validate(_json);

    [Benchmark(Baseline = true)]
    public StockRow[]? Deserialize() => JsonSerializer.Deserialize(_json, _contract);

    [Benchmark]
    public async Task<StockRow[]?> ParseDeltas()
    {
        await foreach (var partial in _reader.ReadAsync(Deltas()).ConfigureAwait(false))
        {
            if (partial.IsFinal && partial.HasValue)
            {
                return partial.Value;
            }
        }
        throw new InvalidOperationException("The synthetic benchmark payload failed to parse.");
    }

    private async IAsyncEnumerable<string> Deltas()
    {
        await Task.CompletedTask.ConfigureAwait(false);
        foreach (string delta in _deltas)
        {
            yield return delta;
        }
    }
}

public sealed record StockRow(string Code, int Units, string Label);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(StockRow[]))]
internal sealed partial class BenchmarkJsonContext : JsonSerializerContext;
