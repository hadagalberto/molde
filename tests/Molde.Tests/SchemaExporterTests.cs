using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using FsCheck.Xunit;
using Json.Schema;

namespace Molde.Tests;

public sealed class SchemaExporterTests
{
    [Fact]
    public void RegularExpressionSyntaxCannotBorrowBracketsFromTheSchemaWrapper()
    {
        // RegularExpressionAttribute treats an unterminated character class as
        // invalid. A schema wrapper must not accidentally complete the class.
        // https://learn.microsoft.com/dotnet/api/system.componentmodel.dataannotations.regularexpressionattribute
        Assert.ThrowsAny<ArgumentException>(() => new RegularExpressionAttribute("[").IsValid("A"));
        Assert.ThrowsAny<ArgumentException>(() => SchemaExporter.Export(typeof(MalformedPattern)));
    }

    private sealed record MalformedPattern([property: RegularExpression("[")] string Label);
    // Oracle for CLR contract rules: https://learn.microsoft.com/dotnet/standard/serialization/system-text-json/extract-schema
    // JsonSchema.Net independently evaluates every document against the generated schema.
    [Theory]
    [InlineData("""{"stock_code":"A7","batch":4}""", true)]
    [InlineData("""{"stock_code":"A7","batch":4,"note":null}""", true)]
    [InlineData("""{"stock_code":"A7","batch":4,"note":"label","optionalCount":null}""", true)]
    [InlineData("""{"stock_code":"","batch":4}""", true)]
    [InlineData("""{"stock_code":"A7\n","batch":4}""", false)]
    [InlineData("""{"stock_code":"xA7","batch":4}""", false)]
    [InlineData("""{"stock_code":"A7x","batch":4}""", false)]
    [InlineData("""{"stock_code":null,"batch":4}""", false)]
    [InlineData("""{"stock_code":"A7","batch":2}""", false)]
    [InlineData("""{"stock_code":"A7","batch":10}""", false)]
    [InlineData("""{"stock_code":"A7","batch":"4"}""", false)]
    [InlineData("""{"stock_code":"A7","batch":4,"note":"x"}""", false)]
    [InlineData("""{"stock_code":"A7","batch":4,"note":"exceeds max"}""", false)]
    [InlineData("""{"stock_code":"A7","batch":4,"note":"1234567"}""", false)]
    [InlineData("""{"stock_code":"A7","batch":4,"email":"just an annotation"}""", true)]
    [InlineData("""{"stock_code":"A7","batch":4,"extra":1}""", false)]
    [InlineData("""{"stock_code":"A7","Batch":4}""", false)]
    [InlineData("""{"stock_code":"A7"}""", false)]
    [InlineData("""{"batch":4}""", false)]
    public void CombinesSerializationContractAndAttributes(string document, bool valid)
    {
        var options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        };
        JsonObject schema = SchemaExporter.Export(typeof(Stock), options);
        Check(schema, document, valid);
    }

    [Fact]
    public void EmitsDescriptionsFormatsAndTightestLengthLimits()
    {
        JsonObject schema = SchemaExporter.Export(typeof(Stock));
        Assert.Equal("https://json-schema.org/draft/2020-12/schema", schema["$schema"]!.GetValue<string>());
        Assert.Equal("Stock record", schema["description"]!.GetValue<string>());
        JsonNode properties = schema["properties"]!;
        Assert.Equal("Synthetic stock code", properties["stock_code"]!["description"]!.GetValue<string>());
        Assert.Equal(2, properties["Note"]!["minLength"]!.GetValue<int>());
        Assert.Equal(6, properties["Note"]!["maxLength"]!.GetValue<int>());
        Assert.Equal("email", properties["Email"]!["format"]!.GetValue<string>());
        Assert.Equal("uri", properties["Site"]!["format"]!.GetValue<string>());
        Assert.Equal("date-time", properties["Updated"]!["format"]!.GetValue<string>());
        Assert.Equal("uuid", properties["Id"]!["format"]!.GetValue<string>());
        Assert.Equal("uri", properties["Link"]!["format"]!.GetValue<string>());
        Assert.Null(properties["Ignored"]);
    }

    [Theory]
    [InlineData("""{"Note":"AB","Strict":null}""", true)]
    [InlineData("""{"Note":"AB"}""", false)]
    [InlineData("""{"Note":null,"Strict":null}""", false)]
    [InlineData("""{"Note":"AB","Strict":"OK","Offset":null}""", true)]
    public void SupportsSourceGeneratedTypeInfoAndRequiredNullableMembers(string document, bool valid)
    {
        Check(SchemaExporter.Export(ExportContext.Default.MetadataStock), document, valid);
    }

    [Theory]
    [InlineData("""{"Values":[1,2],"Mapping":{"synthetic":3}}""", true)]
    [InlineData("""{"Values":[1],"Mapping":{"synthetic":3}}""", false)]
    [InlineData("""{"Values":[1,2,3,4],"Mapping":{"synthetic":3}}""", false)]
    [InlineData("""{"Values":[1,2],"Mapping":{}}""", false)]
    [InlineData("""{"Values":[1,2],"Mapping":{"synthetic":"3"}}""", false)]
    [InlineData("""{"Values":[1,2],"Mapping":{"synthetic":3,"extra":4}}""", false)]
    public void ExportsCollectionAndDictionaryConstraints(string document, bool valid)
    {
        Check(SchemaExporter.Export(typeof(StockGroup)), document, valid);
    }

    [Theory]
    [InlineData("""{"State":0,"OptionalState":null}""", false, true)]
    [InlineData("""{"State":"inStock","OptionalState":"sold-out"}""", true, true)]
    [InlineData("""{"State":"sold-out","OptionalState":null}""", true, true)]
    [InlineData("""{"State":"SOLD-OUT"}""", true, false)]
    [InlineData("""{"State":"missing"}""", true, false)]
    [InlineData("""{"State":0}""", true, false)]
    [InlineData("""{"State":"inStock"}""", false, false)]
    [InlineData("""{"State":1.5}""", false, false)]
    public void ExportsEnumsUsingConfiguredConverters(string document, bool strings, bool valid)
    {
        var options = new JsonSerializerOptions();
        if (strings)
        {
            options.Converters.Add(new JsonStringEnumConverter<StockState>(JsonNamingPolicy.CamelCase, allowIntegerValues: false));
        }
        Check(SchemaExporter.Export(typeof(StockStatus), options), document, valid);
    }

    [Theory]
    [InlineData("""{"item-kind":"piece","Count":2}""", true)]
    [InlineData("""{"item-kind":7,"Grams":12.25}""", true)]
    [InlineData("""{"item-kind":7,"Count":2}""", false)]
    [InlineData("""{"item-kind":"7","Grams":12}""", false)]
    [InlineData("""{"item-kind":"forged","Count":2}""", false)]
    [InlineData("""{"Count":2}""", false)]
    public void ExportsPolymorphismWithDiscriminator(string document, bool valid)
    {
        Check(SchemaExporter.Export(typeof(Item)), document, valid);
    }

    [Theory]
    [InlineData("""{"Value":1,"next~/%#é":{"Value":2,"next~/%#é":{"Value":3,"next~/%#é":null}}}""", true)]
    [InlineData("""{"Value":1,"next~/%#é":{"Value":2,"next~/%#é":{"Value":"x"}}}""", false)]
    [InlineData("""{"Value":1,"next~/%#é":null}""", true)]
    public void RewritesRecursiveReferencesUnderDefinitionsAndEscapesUriFragments(string document, bool valid)
    {
        // The root is a non-null copy of the exporter's entry. Nested uses keep
        // referencing the exporter graph under $defs/root.
        JsonObject schema = SchemaExporter.Export(typeof(Link));
        Assert.NotNull(schema["$defs"]!["root"]);
        Assert.Null(schema["$ref"]);
        Assert.Contains("\"$ref\":\"#/$defs/root", schema.ToJsonString(), StringComparison.Ordinal);
        Check(schema, document, valid);
    }

    [Theory]
    [InlineData("""{"Value":1,"Children":[{"Value":2,"Children":[{"Value":3}]}]}""", true)]
    [InlineData("""{"Value":1,"Children":[{"Value":2,"Children":[{"Value":"3"}]}]}""", false)]
    public void ExportsRecursiveCollection(string document, bool valid)
    {
        Check(SchemaExporter.Export(typeof(Tree)), document, valid);
    }

    [Property(MaxTest = 150, Replay = "64103,51377")]
    public void GeneratedRecursiveDocumentsAgreeWithJsonSchemaNet(int depthSeed, int invalidSeed, bool invalid)
    {
        int depth = 1 + Math.Abs(depthSeed % 12);
        int invalidDepth = Math.Abs(invalidSeed % depth);
        JsonObject? child = null;
        for (int index = 0; index < depth; index++)
        {
            var node = new JsonObject
            {
                ["Value"] = invalid && index == invalidDepth ? JsonValue.Create("invalid") : JsonValue.Create(index),
            };
            if (child is not null)
            {
                node["Children"] = new JsonArray(child);
            }
            child = node;
        }

        // Each level needs an integer Value. If supplied, Children contains nodes with that same contract.
        Check(SchemaExporter.Export(typeof(Tree)), child!.ToJsonString(), !invalid);
    }

    [Theory]
    [InlineData("0.125", false)]
    [InlineData("0.250", true)]
    [InlineData("0.375", true)]
    [InlineData("0.376", false)]
    public void ExportsCultureInvariantDecimalBounds(string value, bool valid)
    {
        // The attribute uses invariant decimal limits regardless of the thread culture.
        CultureInfo previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("pt-BR");
            Check(SchemaExporter.Export(typeof(Mass)), $$"""{"Grams":{{value}}}""", valid);
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Fact]
    public void UsesCallerContractResolver()
    {
        var resolver = new DefaultJsonTypeInfoResolver();
        resolver.Modifiers.Add(info =>
        {
            if (info.Type == typeof(Tree))
            {
                info.Properties.Single(property => property.Name == "Value").Name = "modified";
            }
        });
        JsonObject schema = SchemaExporter.Export(typeof(Tree), new JsonSerializerOptions { TypeInfoResolver = resolver });
        Check(schema, """{"modified":1}""", true);
        Check(schema, """{"Value":1}""", false);
    }

    [Fact]
    public void ExportsUnrestrictedConverterSchemaAsAnObjectWithDialect()
    {
        var options = new JsonSerializerOptions();
        options.Converters.Add(new ConstantConverter());
        var schema = SchemaExporter.Export(typeof(Stock), options);
        Check(schema, "123", true);
        // Molde's reference-root contract (SPEC.md) requires a non-null payload
        // even when the serializer cannot describe the custom converter.
        // https://json-schema.org/draft/2020-12/json-schema-core#section-10.2.1.4
        Check(schema, "null", false);
    }

    private static void Check(JsonObject schema, string document, bool expected)
    {
        string text = schema.ToJsonString();
        var oracle = JsonSchema.FromText(text);
        Assert.Equal(expected, oracle.Evaluate(JsonElement.Parse(document)).IsValid);
        Assert.Equal(expected, SchemaValidator.Parse(text).Validate(document).Count == 0);
    }

    [Description("Stock record")]
    public sealed class Stock
    {
        [Description("Synthetic stock code")]
        [JsonPropertyName("stock_code")]
        [RegularExpression("[A-Z][0-9]")]
        public required string Code { get; init; }

        [Range(2, 10, MinimumIsExclusive = true, MaximumIsExclusive = true)]
        [JsonRequired]
        public int Batch { get; init; }

        [StringLength(8, MinimumLength = 1)]
        [MinLength(2)]
        [MaxLength(6)]
        public string? Note { get; init; }

        [EmailAddress]
        public string? Email { get; init; }

        [Url]
        public string? Site { get; init; }

        public DateTimeOffset Updated { get; init; }
        public Guid Id { get; init; }
        public Uri? Link { get; init; }
        public int? OptionalCount { get; init; }

        [JsonIgnore]
        public string? Ignored { get; init; }
    }

    public sealed record StockGroup(
        [property: MinLength(2), MaxLength(3)] int[] Values,
        [property: MinLength(1), MaxLength(1)] Dictionary<string, int> Mapping);

    public enum StockState
    {
        InStock,
        [JsonStringEnumMemberName("sold-out")]
        SoldOut,
    }

    public sealed record StockStatus(StockState State)
    {
        public StockState? OptionalState { get; init; }
    }

    [JsonPolymorphic(TypeDiscriminatorPropertyName = "item-kind")]
    [JsonDerivedType(typeof(Piece), "piece")]
    [JsonDerivedType(typeof(Weight), 7)]
    public abstract record Item;
    public sealed record Piece(int Count) : Item;
    public sealed record Weight(decimal Grams) : Item;

    public sealed record Link(int Value)
    {
        [JsonPropertyName("next~/%#é")]
        public Link? Next { get; init; }
    }

    public sealed record Tree(int Value)
    {
        public List<Tree>? Children { get; init; }
    }

    public sealed record Mass(
        [property: Range(typeof(decimal), "0.125", "0.375", ParseLimitsInInvariantCulture = true, MinimumIsExclusive = true)]
        decimal Grams);

    private sealed class ConstantConverter : JsonConverter<Stock>
    {
        public override Stock Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
            => new() { Code = reader.GetInt32().ToString(CultureInfo.InvariantCulture), Batch = 4 };

        public override void Write(Utf8JsonWriter writer, Stock value, JsonSerializerOptions options)
            => writer.WriteNumberValue(int.Parse(value.Code, CultureInfo.InvariantCulture));
    }
}

internal sealed record MetadataStock(string Note, string? Strict, int? Offset = null);

[JsonSerializable(typeof(MetadataStock))]
internal sealed partial class ExportContext : JsonSerializerContext;
