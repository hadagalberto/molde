using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Molde.Generator;

namespace Molde.Tests;

public sealed class GeneratorTests
{
    private static readonly MetadataReference[] PlatformReferences =
        ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Select(path => (MetadataReference)MetadataReference.CreateFromFile(path)).ToArray();

    [Fact]
    public async Task GeneratedParserUsesTheContextAndTheEmbeddedConstraints()
    {
        // The naming policy and enum converter are specified by the context.
        // JsonPropertyName overrides the naming policy. The required modifier
        // still applies to units, and StringLength caps the canonical wire label.
        // A nullable enum allows null alongside its declared names and integer fallback.
        // https://learn.microsoft.com/dotnet/standard/serialization/system-text-json/customize-properties
        // https://learn.microsoft.com/dotnet/standard/serialization/system-text-json/required-properties
        // https://json-schema.org/draft/2020-12/json-schema-validation#name-maxlength
        string schema = GeneratedStock.MoldeContract.SchemaJson;
        var reference = Json.Schema.JsonSchema.FromText(schema);
        var validator = SchemaValidator.Parse(schema);
        const string valid = """{"shelf/code":"A7","units":2,"state":"InStock","tags":["A"],"bins":{"west":3}}""";
        string[] invalid =
        [
            """{"shelf/code":"A7","state":"InStock"}""",
            """{"shelf/code":"A123","units":2,"state":"InStock"}""",
            """{"shelf/code":"A7","units":-1,"state":"InStock"}""",
            """{"shelf/code":"A7","units":2,"state":false}""",
            """{"shelf/code":"A7","units":2,"state":"unknown"}""",
            """{"shelf/code":"A7","units":2,"tags":[6]}""",
            """{"shelf/code":"A7","units":2,"bins":{"west":"3"}}""",
            """{"shelf/code":"A7","units":2,"excess":0}""",
        ];
        Assert.True(reference.Evaluate(JsonElement.Parse(valid)).IsValid);
        Assert.Empty(validator.Validate(valid));
        foreach (string document in invalid)
        {
            Assert.False(reference.Evaluate(JsonElement.Parse(document)).IsValid);
            Assert.NotEmpty(validator.Validate(document));
        }
        var properties = JsonElement.Parse(schema).GetProperty("properties");
        Assert.Equal("Shelf <code>.", properties.GetProperty("shelf/code").GetProperty("description").GetString());
        Assert.Equal("Available units.", properties.GetProperty("units").GetProperty("description").GetString());

        var reader = GeneratedStock.MoldeContract.CreateStream();
        const string prefix = "{\"shelf/code\":\"A";
        var snapshots = await ReadAsync(reader, prefix, valid[prefix.Length..]);
        Assert.Equal("A", snapshots[0].Value?.Code);
        var final = snapshots[^1];
        Assert.True(final.IsFinal);
        Assert.False(final.Doomed);
        Assert.Equal(2, final.Value!.Units);
        Assert.Equal(GeneratedStockState.InStock, final.Value.State);
        Assert.Equal("/shelf~1code", final.Completed[0]);

        const string nullState = """{"shelf/code":"A7","units":2,"state":null}""";
        Assert.True(reference.Evaluate(JsonElement.Parse(nullState)).IsValid);
        var nullResult = Assert.Single(await ReadAsync(reader, nullState), snapshot => snapshot.IsFinal);
        Assert.False(nullResult.Doomed);
        Assert.Null(Assert.IsType<GeneratedStock>(nullResult.Value).State);

        var doomed = Assert.Single(await ReadAsync(reader, """{"shelf/code":"ABCD"""));
        Assert.True(doomed.Doomed);
        Assert.Equal("/shelf~1code", doomed.Error.InstanceLocation);
        Assert.Equal("/properties/shelf~1code/maxLength", doomed.Error.KeywordLocation);

        static async Task<List<Partial<GeneratedStock>>> ReadAsync(MoldeStream<GeneratedStock> stream, params string[] parts)
        {
            var values = new List<Partial<GeneratedStock>>();
            await foreach (var value in stream.ReadAsync(Deltas(), TestContext.Current.CancellationToken))
            {
                values.Add(value);
            }
            return values;

            async IAsyncEnumerable<string> Deltas()
            {
                await Task.Yield();
                foreach (string part in parts)
                {
                    yield return part;
                }
            }
        }
    }

    [Fact]
    public void RecursionPreservesNestedRequiredPropertiesAndCompilesForOpenAi()
    {
        // Draft 2020-12 applies the reference to each child instance.
        // https://json-schema.org/draft/2020-12/json-schema-core#name-direct-references-with-ref
        // OpenAI permits local definitions and recursive references, and requires
        // every property to be required in its strict wire contract.
        // https://developers.openai.com/api/docs/guides/structured-outputs#supported-schemas
        var schema = GeneratedNode.MoldeContract.Compile(SchemaDialect.OpenAIStrict);
        Assert.Empty(schema.Validate("""{"id":1,"child":{"id":2,"child":null}}"""));
        Assert.NotEmpty(schema.Validate("""{"id":1,"child":{"child":null}}"""));
        Assert.NotEmpty(schema.Validate("""{"id":1,"child":{}}"""));
    }

    [Fact]
    public async Task DiscriminatorSelectsTheDerivedType()
    {
        // The discriminator selects the derived contract, including its required members.
        // https://learn.microsoft.com/dotnet/standard/serialization/system-text-json/polymorphism
        const string json = """{"entry":{"kind":"batch","units":7}}""";
        var reader = GeneratedEnvelope.MoldeContract.CreateStream();
        Partial<GeneratedEnvelope>? terminal = null;
        await foreach (var snapshot in reader.ReadAsync(Delta(), TestContext.Current.CancellationToken))
        {
            if (snapshot.IsFinal)
            {
                terminal = snapshot;
            }
        }
        Assert.Equal(new GeneratedBatch(7), terminal?.Value?.Entry);
        var contract = GeneratedEnvelope.MoldeContract.Compile(SchemaDialect.Generic);
        Assert.Empty(contract.Validate(json));
        Assert.NotEmpty(contract.Validate("""{"entry":{"kind":"batch"}}"""));
        Assert.NotEmpty(contract.Validate("""{"entry":{"kind":"unknown","units":7}}"""));
        Assert.NotEmpty(contract.Validate("""{"entry":{"kind":7,"units":7}}"""));

        static async IAsyncEnumerable<string> Delta()
        {
            await Task.Yield();
            yield return json;
        }
    }

    [Fact]
    public void SchemaLiteralsFromRoslynCoverCollectionsInheritanceAndDiscriminators()
    {
        // Roslyn must produce constants for the same models used in the compiled
        // runtime tests. These hand-written vectors exercise draft 2020-12 local
        // references, discriminator constants and assertions on collection items.
        // https://json-schema.org/draft/2020-12/json-schema-core
        // https://json-schema.org/draft/2020-12/json-schema-validation
        string source = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "GeneratorFixtures.cs"));
        var result = Assert.Single(Run(source).Driver.GetRunResult().Results);
        Assert.Empty(result.Diagnostics);
        var schemas = result.GeneratedSources.ToDictionary(item => item.HintName, item => GetLiteral(item.SyntaxTree));
        var stock = Json.Schema.JsonSchema.FromText(schemas["Molde.Tests.GeneratedStock.Molde.g.cs"]);
        Assert.True(stock.Evaluate(JsonElement.Parse("""{"shelf/code":"K2","units":3,"bins":{"x":2}}""")).IsValid);
        Assert.False(stock.Evaluate(JsonElement.Parse("""{"shelf/code":"K2","units":3,"tags":[3]}""")).IsValid);
        var node = Json.Schema.JsonSchema.FromText(schemas["Molde.Tests.GeneratedNode.Molde.g.cs"]);
        Assert.True(node.Evaluate(JsonElement.Parse("""{"id":1,"child":{"id":2,"child":null}}""")).IsValid);
        Assert.False(node.Evaluate(JsonElement.Parse("""{"id":1,"child":{"id":"2","child":null}}""")).IsValid);
        var envelope = Json.Schema.JsonSchema.FromText(schemas["Molde.Tests.GeneratedEnvelope.Molde.g.cs"]);
        Assert.True(envelope.Evaluate(JsonElement.Parse("""{"entry":{"kind":7,"code":"A7"}}""")).IsValid);
        Assert.False(envelope.Evaluate(JsonElement.Parse("""{"entry":{"kind":8,"code":"A7"}}""")).IsValid);
    }

    [Theory]
    [InlineData("public class Model;", "[JsonSerializable(typeof(Model))]", "partial")]
    [InlineData("public partial class Model<T>;", "[JsonSerializable(typeof(Model<int>))]", "generic")]
    [InlineData("public partial class Model;", "", "JsonSerializable")]
    [InlineData("public partial class Model;", "[JsonSerializable(typeof(Model), GenerationMode = JsonSourceGenerationMode.Serialization)]", "metadata")]
    [InlineData("public partial class Model { public System.Type? Value { get; set; } }", "[JsonSerializable(typeof(Model))]", "System.Type")]
    [InlineData("public partial class Model { public int MoldeContract { get; set; } }", "[JsonSerializable(typeof(Model))]", "MoldeContract")]
    [InlineData("public ref partial struct Model;", "[JsonSerializable(typeof(Model))]", "partial")]
    [InlineData("public partial class Model { public Model(int n) { } public Model(string s) { } }", "[JsonSerializable(typeof(Model))]", "constructor")]
    [InlineData("public partial class Model { public System.Collections.Generic.Dictionary<int, int>? Map { get; set; } }", "[JsonSerializable(typeof(Model))]", "string-keyed")]
    [InlineData("public partial class Model { public System.Collections.Generic.Queue<int>? Queue { get; set; } }", "[JsonSerializable(typeof(Model))]", "generic contract")]
    [InlineData("public partial class Model { [JsonNumberHandling(JsonNumberHandling.WriteAsString)] public int Number { get; set; } }", "[JsonSerializable(typeof(Model))]", "JsonNumberHandling")]
    // A derived converter attribute can supply the converter at runtime.
    // https://learn.microsoft.com/dotnet/api/system.text.json.serialization.jsonconverterattribute.createconverter
    [InlineData("""
        [SyntheticConverter] public partial class Model;
        public sealed class SyntheticConverterAttribute : JsonConverterAttribute
        {
            public override JsonConverter CreateConverter(System.Type typeToConvert) => new ModelConverter();

            private sealed class ModelConverter : JsonConverter<Model>
            {
                public override Model Read(ref Utf8JsonReader reader, System.Type type, JsonSerializerOptions options) =>
                    reader.GetString() == "stock" ? new Model() : throw new JsonException();
                public override void Write(Utf8JsonWriter writer, Model value, JsonSerializerOptions options) =>
                    writer.WriteStringValue("stock");
            }
        }
        """, "[JsonSerializable(typeof(Model))]", "SyntheticConverterAttribute")]
    [InlineData("public partial class Model { [JsonPropertyName(\"X\")] public int Number { get; set; } public int X { get; set; } }", "[JsonSerializable(typeof(Model))]", "Duplicate")]
    [InlineData("public partial class Model { [System.ComponentModel.DataAnnotations.MaxLength(0)] public string? X { get; set; } }", "[JsonSerializable(typeof(Model))]", "length")]
    [InlineData("public partial class Model { [System.ComponentModel.DataAnnotations.MaxLength(2)] public int X { get; set; } }", "[JsonSerializable(typeof(Model))]", "Length annotations")]
    [InlineData("public partial class Model { [System.ComponentModel.DataAnnotations.Range(typeof(int), \"oops\", \"2\")] public int X { get; set; } }", "[JsonSerializable(typeof(Model))]", "finite numbers")]
    [InlineData("public partial class Model { [System.ComponentModel.DataAnnotations.Range(typeof(System.DateTime), \"2030-01-01\", \"2030-12-31\")] public int X { get; set; } }", "[JsonSerializable(typeof(Model))]", "operand type")]
    [InlineData("public partial class Model { [System.ComponentModel.DataAnnotations.RegularExpression(\"[\")] public string? X { get; set; } }", "[JsonSerializable(typeof(Model))]", "regular expression")]
    [InlineData("public partial class Model;", "[JsonSourceGenerationOptions(JsonSerializerDefaults.Web), JsonSerializable(typeof(Model))]", "context settings")]
    [InlineData("public partial class Model;", "[JsonSourceGenerationOptions(PropertyNamingPolicy = (JsonKnownNamingPolicy)100), JsonSerializable(typeof(Model))]", "naming policy")]
    [InlineData("public partial class Model;", "[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Serialization), JsonSerializable(typeof(Model))]", "metadata")]
    [InlineData("public abstract partial class Model;", "[JsonSerializable(typeof(Model))]", "abstract base")]
    [InlineData("[JsonDerivedType(typeof(Other))] public abstract partial class Model; public class Other : Model;", "[JsonSerializable(typeof(Model))]", "discriminators")]
    [InlineData("[JsonDerivedType(typeof(Other), \"product\")] public abstract partial class Model; public class Other : Model { [JsonPropertyName(\"$type\")] public string? X { get; set; } }", "[JsonSerializable(typeof(Model))]", "conflicts")]
    public void UnsupportedContractsReportAnErrorWithoutEmittingCode(string model, string registration, string reason)
    {
        string code = $$"""
            using Molde;
            using System.Text.Json;
            using System.Text.Json.Serialization;
            {{registration}}
            public partial class Context : JsonSerializerContext;
            [MoldeSchema(typeof(Context))]
            {{model}}
            """;
        var (_, driver) = Run(code);
        var result = Assert.Single(driver.GetRunResult().Results);
        Assert.Empty(result.GeneratedSources);
        var diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal("MOLDE001", diagnostic.Id);
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        Assert.Contains(reason, diagnostic.GetMessage(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("\"A\"", "null", true)]
    [InlineData("\"\\u0000\"", "\"\\uFFFF\"", true)]
    [InlineData("\"\\uD83D\\uDE80\"", "null", false)]
    [InlineData("\"A\"", "\"\\uD83D\\uDE80\"", false)]
    [InlineData("\"AB\"", "null", false)]
    public void ExportedCharSchemasAgreeWithSystemTextJson(string symbol, string alternate, bool valid)
    {
        // The built-in converter accepts exactly one UTF-16 code unit.
        // https://github.com/dotnet/runtime/blob/v10.0.0/src/libraries/System.Text.Json/src/System/Text/Json/Serialization/Converters/Value/CharConverter.cs
        var metadata = GeneratorJsonContext.Default.GeneratedMarker;
        string instance = $$"""{"symbol":{{symbol}},"alternate":{{alternate}}}""";
        if (valid)
        {
            Assert.NotNull(JsonSerializer.Deserialize(instance, metadata));
        }
        else
        {
            Assert.Throws<JsonException>(() => JsonSerializer.Deserialize(instance, metadata));
        }
        Assert.Equal(valid, SchemaValidator.Parse(GeneratedMarker.MoldeContract.SchemaJson).Validate(instance).Count == 0);
        Assert.Equal(valid, SchemaValidator.Parse(SchemaExporter.Export(metadata).ToJsonString()).Validate(instance).Count == 0);
    }

    [Theory]
    [InlineData("\"A\"", true, true)]
    [InlineData("\"\\n\"", true, false)]
    [InlineData("\"\\uD83D\\uDE80\"", false, false)]
    public void CharAnnotationAndSerializerConstraintsBothApply(string symbol, bool fitsChar, bool valid)
    {
        // The built-in converter requires one UTF-16 code unit. The .NET
        // regular expression .* does not match a whole newline without Singleline.
        // https://learn.microsoft.com/dotnet/standard/base-types/regular-expression-options#single-line-mode
        // https://github.com/dotnet/runtime/blob/v10.0.0/src/libraries/System.Text.Json/src/System/Text/Json/Serialization/Converters/Value/CharConverter.cs
        var metadata = GeneratorJsonContext.Default.GeneratedPatternMarker;
        string instance = $$"""{"symbol":{{symbol}}}""";
        if (fitsChar)
        {
            var value = JsonSerializer.Deserialize(instance, metadata)!;
            Assert.Equal(valid, new System.ComponentModel.DataAnnotations.RegularExpressionAttribute(".*").IsValid(value.Symbol));
        }
        else
        {
            Assert.Throws<JsonException>(() => JsonSerializer.Deserialize(instance, metadata));
        }
        Assert.Equal(valid, SchemaValidator.Parse(GeneratedPatternMarker.MoldeContract.SchemaJson).Validate(instance).Count == 0);
        Assert.Equal(valid, SchemaValidator.Parse(SchemaExporter.Export(metadata).ToJsonString()).Validate(instance).Count == 0);
    }

    [Fact]
    public void GeneratedTimeSpanUsesTheSerializerConstantFormat()
    {
        // The .NET 10 TimeSpan converter writes the invariant 'c' format
        // and exports a pattern for that shape, independently of JSON Schema's ISO duration.
        // https://github.com/dotnet/runtime/blob/v10.0.0/src/libraries/System.Text.Json/src/System/Text/Json/Serialization/Converters/Value/TimeSpanConverter.cs
        const string source = """
            using System;
            using System.Text.Json.Serialization;
            using Molde;
            [JsonSerializable(typeof(Model))]
            public partial class Context : JsonSerializerContext;
            [MoldeSchema(typeof(Context))]
            public partial record Model(TimeSpan Elapsed);
            """;
        var result = Assert.Single(Run(source).Driver.GetRunResult().Results);
        string schema = GetLiteral(Assert.Single(result.GeneratedSources).SyntaxTree);
        var elapsed = JsonElement.Parse(schema).GetProperty("properties").GetProperty("Elapsed");
        Assert.False(elapsed.TryGetProperty("format", out _));
        var validator = SchemaValidator.Parse(schema);
        Assert.Empty(validator.Validate("""{"Elapsed":"-1.02:03:04.5000000"}"""));
        Assert.Empty(validator.Validate("""{"Elapsed":"00:00:00"}"""));
        Assert.NotEmpty(validator.Validate("""{"Elapsed":"PT1H"}"""));
        Assert.NotEmpty(validator.Validate("""{"Elapsed":"01:00:00\n"}"""));
    }

    [Fact]
    public void NonSerializerContextProducesTheContractDiagnostic()
    {
        var result = Assert.Single(Run("""
            [Molde.MoldeSchema(typeof(Context))]
            public partial class Model;
            public class Context;
            """).Driver.GetRunResult().Results);
        Assert.Empty(result.GeneratedSources);
        var diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal("MOLDE001", diagnostic.Id);
        Assert.Contains("JsonSerializerContext", diagnostic.GetMessage(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);
    }

    [Fact]
    public void GeneratedScalarShapesAndAnnotationMappingsAgreeWithTheSpecifications()
    {
        const string source = """
            #nullable enable
            using System;
            using System.ComponentModel.DataAnnotations;
            using System.Text.Json.Serialization;
            using System.Collections.Generic;
            using Molde;
            [JsonSourceGenerationOptions(IncludeFields = true)]
            [JsonSerializable(typeof(Model))]
            public partial class Context : JsonSerializerContext;
            public enum Level { Low, High }
            [MoldeSchema(typeof(Context)), JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
            public partial record struct Model
            {
                public Guid Id;
                public DateTimeOffset Timestamp { get; set; }
                public DateOnly Date { get; set; }
                public TimeOnly Time { get; set; }
                public TimeSpan Duration { get; set; }
                public Uri? Page { get; set; }
                public char Initial { get; set; }
                public byte[]? Bytes { get; set; }
                public Level Level { get; set; }
                public float Fraction { get; set; }
                public Half Half { get; set; }
                public Int128 Wide { get; set; }
                [JsonIgnore] public Type? Ignored { get; set; }
                [JsonInclude, JsonRequired] internal int Version;
                [EmailAddress] public string? Contact { get; set; }
                [Url] public string? Link { get; set; }
                [StringLength(3), RegularExpression("[A-Z]+")] public string? Label { get; set; }
                [MinLength(1), MaxLength(2)] public int[]? Scores { get; set; }
                [MinLength(1), MaxLength] public IDictionary<string, int?>? Map { get; set; }
                [Range(typeof(sbyte), "-1", "3")] public sbyte A { get; set; }
                [Range(typeof(byte), "0", "3")] public byte B { get; set; }
                [Range(typeof(short), "-1", "3")] public short C { get; set; }
                [Range(typeof(ushort), "0", "3")] public ushort D { get; set; }
                [Range(typeof(uint), "0", "3")] public uint E { get; set; }
                [Range(typeof(long), "-1", "3")] public long F { get; set; }
                [Range(typeof(ulong), "0", "3")] public ulong G { get; set; }
                [Range(typeof(decimal), "0.1", "0.3", MinimumIsExclusive = true, MaximumIsExclusive = true)]
                public decimal H { get; set; }
                [Range(typeof(float), "0", "3")] public float I { get; set; }
                [Range(0.1, 0.3)] public double J { get; set; }
                [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
                public Nested? Child { get; set; }
            }
            public class Nested
            {
                public Nested() {}
                public Nested(int version) {}
                public Nested? Next { get; set; }
            }
            """;
        string schema = GetSchema(Run(source).Driver);
        var reference = Json.Schema.JsonSchema.FromText(schema);
        // Source-generated names and recognized BCL formats follow System.Text.Json.
        // A numeric value strictly between 0.1 and 0.3 satisfies the exclusive range.
        // https://learn.microsoft.com/dotnet/standard/serialization/system-text-json/extract-schema
        // https://json-schema.org/draft/2020-12/json-schema-validation
        Assert.True(reference.Evaluate(JsonElement.Parse("""{"Version":1,"H":0.2,"Label":"A","Bytes":"YQ==","Scores":[1],"Map":{"A":null}}""")).IsValid);
        foreach (string invalid in new[]
        {
            """{"H":0.2}""", """{"Version":1,"H":0.1}""", """{"Version":1,"H":0.3}""", """{"Version":1,"Label":"xA"}""",
            """{"Version":1,"Label":"ABCD"}""", """{"Version":1,"Scores":[]}""", """{"Version":1,"Scores":[1,2,3]}""",
            """{"Version":1,"Map":{}}""", """{"Version":1,"Bytes":[1]}""", """{"Version":1,"Level":"Low"}""",
            """{"Version":1,"Initial":"AB"}""", """{"Version":1,"Ignored":"unexpected"}""",
        })
        {
            Assert.False(reference.Evaluate(JsonElement.Parse(invalid)).IsValid);
        }
        var properties = JsonElement.Parse(schema).GetProperty("properties");
        Assert.Equal("uuid", properties.GetProperty("Id").GetProperty("format").GetString());
        Assert.Equal("date-time", properties.GetProperty("Timestamp").GetProperty("format").GetString());
        Assert.Equal("date", properties.GetProperty("Date").GetProperty("format").GetString());
        Assert.Equal("time", properties.GetProperty("Time").GetProperty("format").GetString());
        Assert.Equal("uri", properties.GetProperty("Page").GetProperty("format").GetString());
        Assert.Equal("email", properties.GetProperty("Contact").GetProperty("format").GetString());
        Assert.Equal("uri", properties.GetProperty("Link").GetProperty("format").GetString());
    }

    [Theory]
    [InlineData("SnakeCaseLower", "stock_code")]
    [InlineData("SnakeCaseUpper", "STOCK_CODE")]
    [InlineData("KebabCaseLower", "stock-code")]
    [InlineData("KebabCaseUpper", "STOCK-CODE")]
    public void NamingPoliciesProduceCanonicalKeys(string policy, string key)
    {
        // The Microsoft naming table specifies the separators and casing.
        // https://learn.microsoft.com/dotnet/standard/serialization/system-text-json/customize-properties#use-a-built-in-naming-policy
        string code = $$"""
            using Molde;
            using System.Text.Json.Serialization;
            [JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.{{policy}})]
            [JsonSerializable(typeof(Model), TypeInfoPropertyName = "Special")]
            public partial class Context : JsonSerializerContext;
            [MoldeSchema(typeof(Context))]
            public partial struct Model { public required int StockCode { get; init; } }
            """;
        string schema = GetSchema(Run(code).Driver);
        var reference = Json.Schema.JsonSchema.FromText(schema);
        Assert.True(reference.Evaluate(JsonElement.Parse($$"""{"{{key}}":2}""")).IsValid);
        Assert.False(reference.Evaluate(JsonElement.Parse("""{"StockCode":2}""")).IsValid);
    }

    [Fact]
    public void GeneratorCachesResultsWhenUnrelatedSourceChanges()
    {
        const string code = """
            using Molde;
            using System.Text.Json.Serialization;
            [JsonSerializable(typeof(Model))]
            public partial class Context : JsonSerializerContext;
            [MoldeSchema(typeof(Context))]
            public partial class Model { public bool Enabled { get; set; } }
            """;
        var (compilation, driver) = Run(code);
        const string expected = """
            {"$schema":"https://json-schema.org/draft/2020-12/schema","type":"object","properties":{"Enabled":{"type":"boolean"}}}
            """;
        // A requested root is non-null, as in Microsoft.Extensions.AI's exporter. A bool serializes as a JSON boolean.
        // https://learn.microsoft.com/dotnet/api/microsoft.extensions.ai.aijsonutilities.createjsonschema
        // https://learn.microsoft.com/dotnet/standard/serialization/system-text-json/extract-schema
        Assert.True(JsonElement.DeepEquals(JsonElement.Parse(expected), JsonElement.Parse(GetSchema(driver))));
        driver = driver.RunGenerators(compilation.AddSyntaxTrees(CSharpSyntaxTree.ParseText(
            "internal class Unrelated;", cancellationToken: TestContext.Current.CancellationToken)), TestContext.Current.CancellationToken);
        var steps = Assert.Single(driver.GetRunResult().Results).TrackedSteps["MoldeSchema"];
        Assert.Contains(steps.SelectMany(step => step.Outputs), output =>
            output.Reason is IncrementalStepRunReason.Cached or IncrementalStepRunReason.Unchanged);
        Assert.True(JsonElement.DeepEquals(JsonElement.Parse(expected), JsonElement.Parse(GetSchema(driver))));
    }

    private static string GetSchema(GeneratorDriver driver)
    {
        var result = Assert.Single(driver.GetRunResult().Results);
        Assert.Empty(result.Diagnostics);
        return GetLiteral(Assert.Single(result.GeneratedSources).SyntaxTree);
    }

    private static string GetLiteral(SyntaxTree tree)
    {
        var schema = Assert.Single(tree.GetRoot(TestContext.Current.CancellationToken).DescendantNodes()
            .OfType<VariableDeclaratorSyntax>(), declaration => declaration.Identifier.ValueText == "SchemaJson");
        return Assert.IsType<LiteralExpressionSyntax>(schema.Initializer?.Value).Token.ValueText;
    }

    private static (CSharpCompilation Compilation, GeneratorDriver Driver) Run(string code)
    {
        var compilation = CSharpCompilation.Create("Fixture",
            [CSharpSyntaxTree.ParseText(code, cancellationToken: TestContext.Current.CancellationToken)], PlatformReferences,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
        GeneratorDriver driver = CSharpGeneratorDriver.Create([new MoldeSchemaGenerator().AsSourceGenerator()],
            driverOptions: new GeneratorDriverOptions(disabledOutputs: IncrementalGeneratorOutputKind.None, trackIncrementalGeneratorSteps: true));
        return (compilation, driver.RunGenerators(compilation, TestContext.Current.CancellationToken));
    }
}
