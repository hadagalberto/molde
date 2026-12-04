using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Molde.Tests;

// Regression tests for polymorphic contracts in provider dialects.
//
// System.Text.Json exports a [JsonPolymorphic] type as a union whose sibling
// `required` lists the discriminator. The serializer requires that discriminator,
// and by default it must be the first property of the object.
// https://learn.microsoft.com/dotnet/standard/serialization/system-text-json/polymorphism
//
// Draft 2020-12 evaluates `required` and `anyOf` on the same instance (§10.2.1.2,
// validation §6.5.3), so {required: R, anyOf: [B1..Bn]} accepts the same instances
// as anyOf: [B1 ∧ required R, ..., Bn ∧ required R]. Moving R into each object
// branch is an equivalence, not a relaxation.
// https://json-schema.org/draft/2020-12/json-schema-core#section-10.2.1.2
public sealed class PolymorphicDialectTests
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerOptions.Default)
    {
        TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
    };

    public static TheoryData<SchemaDialect> ProviderDialects() =>
    [
        SchemaDialect.OpenAIStrict, SchemaDialect.Anthropic, SchemaDialect.Gemini,
        SchemaDialect.GeminiResponseSchema, SchemaDialect.Ollama,
    ];

    [Theory]
    [MemberData(nameof(ProviderDialects))]
    public void PolymorphicRootCompilesAndRoundTripsThroughTheSerializer(SchemaDialect dialect)
    {
        CompiledSchema compiled = SchemaExporter.ExportForDialect(typeof(PolyShape), dialect, Options);

        AssertDiscriminatorBranches(compiled.Schema, dialect, "circle", "square");
        Assert.Contains(compiled.Transforms, transform =>
            transform.Rule == "distribute-required" && transform.SemanticImpact == SchemaSemanticImpact.None);

        const string circle = """{"kind":"circle","Radius":2.5,"Label":"A7"}""";
        var value = Assert.IsType<PolyCircle>(Decode<PolyShape>(compiled, circle));
        Assert.Equal(new PolyCircle("A7", 2.5), value);
        const string square = """{"kind":"square","Side":3,"Label":"B2"}""";
        Assert.Equal(new PolySquare("B2", 3), Assert.IsType<PolySquare>(Decode<PolyShape>(compiled, square)));

        // The original contract still rejects a payload without its discriminator.
        Assert.NotEmpty(compiled.Validate(Wire(compiled, """{"Radius":2.5,"Label":"A7"}""")));
    }

    [Theory]
    [MemberData(nameof(ProviderDialects))]
    public void NestedPolymorphicPropertyCompilesForEveryProvider(SchemaDialect dialect)
    {
        CompiledSchema compiled = SchemaExporter.ExportForDialect(typeof(PolyHolder), dialect, Options);

        const string payload = """{"Shape":{"kind":"square","Side":1,"Label":"C3"}}""";
        var holder = Decode<PolyHolder>(compiled, payload);
        Assert.Equal(new PolySquare("C3", 1), holder!.Shape);
    }

    [Theory]
    [MemberData(nameof(ProviderDialects))]
    public void GeneratedPolymorphicContractCompilesForEveryProvider(SchemaDialect dialect)
    {
        // The generator emits its own schema constant and shares the runtime compiler.
        CompiledSchema compiled = GeneratedEnvelope.MoldeContract.Compile(dialect);
        const string payload = """{"entry":{"kind":"batch","units":7}}""";
        var errors = compiled.Validate(Wire(compiled, payload), out JsonElement decoded);
        Assert.Empty(errors);
        var value = decoded.Deserialize(GeneratorJsonContext.Default.GeneratedEnvelope);
        Assert.Equal(new GeneratedBatch(7), value!.Entry);
    }

    [Fact]
    public void AnthropicToolAcceptsAnObjectWithAPolymorphicParameter()
    {
        // Strict tool input_schema must be an object; its properties may be unions.
        // https://platform.claude.com/docs/en/agents-and-tools/tool-use/strict-tool-use
        CompiledSchema compiled = SchemaExporter.ExportForDialect(typeof(PolyHolder), SchemaDialect.AnthropicTool, Options);
        Assert.Equal("object", compiled.Schema.GetProperty("type").GetString());
        Assert.Empty(compiled.Validate("""{"Shape":{"kind":"circle","Radius":1,"Label":"D4"}}"""));
    }

    [Theory]
    [InlineData(SchemaDialect.OpenAIStrict)]
    [InlineData(SchemaDialect.Anthropic)]
    [InlineData(SchemaDialect.Gemini)]
    [InlineData(SchemaDialect.Ollama)]
    public void NumericDiscriminatorsRemainNonNullConstants(SchemaDialect dialect)
    {
        CompiledSchema compiled = SchemaExporter.ExportForDialect(typeof(Coded), dialect, Options);
        AssertDiscriminatorBranches(compiled.Schema, dialect, 7, 8);
        Assert.Equal(new CodedBin("K"), Assert.IsType<CodedBin>(Decode<Coded>(compiled, """{"$type":7,"Code":"K"}""")));
    }

    [Fact]
    public void ABranchReferenceCannotSilentlyLoseTheUnionRequirement()
    {
        // OpenAI and Anthropic keep $ref sites, which cannot carry an added keyword.
        const string schema = """
            {"required":["kind"],"anyOf":[{"$ref":"#/$defs/a"}],
             "$defs":{"a":{"type":"object","properties":{"kind":{"const":"a"}}}}}
            """;
        var error = Assert.Throws<NotSupportedException>(() => SchemaCompiler.Compile(schema, SchemaDialect.Anthropic));
        Assert.Contains("/anyOf/0", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ARequiredNameMissingFromAClosedBranchIsRejected()
    {
        // The provider closes each branch, so an undeclared required name would make the branch unsatisfiable.
        const string schema = """{"required":["kind"],"anyOf":[{"type":"object","properties":{"code":{"type":"string"}}}]}""";
        Assert.Throws<NotSupportedException>(() => SchemaCompiler.Compile(schema, SchemaDialect.OpenAIStrict));
    }

    [Fact]
    public void AnUntypedBranchThatAcceptsObjectsIsRejected()
    {
        // An untyped allOf branch may still accept objects, so it would need the requirement it cannot hold.
        // Untyped object literals are rejected earlier by every provider profile.
        const string schema = """
            {"required":["kind"],"anyOf":[{"allOf":[{"type":"object","properties":{"kind":{"const":"a"}}}]},{"type":"null"}]}
            """;
        var error = Assert.Throws<NotSupportedException>(() => SchemaCompiler.Compile(schema, SchemaDialect.Anthropic));
        Assert.Contains("'/anyOf/0'", error.Message, StringComparison.Ordinal);
        Assert.Contains("untyped union branch", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(ProviderDialects))]
    public void AUnionWithSiblingPropertiesStillNeedsExplicitBranches(SchemaDialect dialect)
    {
        // Only `required` is distributed. Sibling properties would need a merge with each branch.
        const string schema = """
            {"required":["kind"],"properties":{"kind":{"type":"string"}},
             "anyOf":[{"type":"object","properties":{"kind":{"const":"a"}}}]}
            """;
        var error = Assert.Throws<NotSupportedException>(() => SchemaCompiler.Compile(schema, dialect));
        Assert.Contains("needs explicit branches", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void NonObjectBranchesAreUnaffectedByTheUnionRequirement()
    {
        // `required` ignores non-object instances (validation §6.5.3), so a null branch stays as written.
        const string schema = """
            {"required":["kind"],"anyOf":[{"type":"object","properties":{"kind":{"const":"a"}}},{"type":"null"}]}
            """;
        CompiledSchema compiled = SchemaCompiler.Compile(schema, SchemaDialect.Anthropic);
        Assert.Empty(compiled.Validate("null"));
        Assert.Empty(compiled.Validate("""{"kind":"a"}"""));
        Assert.NotEmpty(compiled.Validate("{}"));
    }

    private static T? Decode<T>(CompiledSchema compiled, string payload)
    {
        var errors = compiled.Validate(Wire(compiled, payload), out JsonElement decoded);
        Assert.True(errors.Count == 0, string.Join("; ", errors.Select(error => $"{error.InstanceLocation} {error.KeywordLocation} {error.Message}")));
        return decoded.Deserialize<T>(Options);
    }

    // OpenAI cannot send a root union, so the compiled schema wraps the payload in a value envelope.
    private static string Wire(CompiledSchema compiled, string payload) =>
        compiled.Transforms.Any(transform => transform.Rule == "wrap-root") ? $$"""{"value":{{payload}}}""" : payload;

    private static void AssertDiscriminatorBranches(JsonElement schema, SchemaDialect dialect, params object[] tags)
    {
        var found = new List<string>();
        foreach (JsonElement branch in Branches(schema))
        {
            JsonElement properties = branch.GetProperty("properties");
            string discriminator = properties.EnumerateObject().First().Name;
            Assert.True(discriminator is "kind" or "$type", branch.GetRawText());
            JsonElement tag = properties.GetProperty(discriminator);
            Assert.DoesNotContain("null", tag.GetRawText(), StringComparison.OrdinalIgnoreCase);
            Assert.False(tag.TryGetProperty("anyOf", out _), tag.GetRawText());
            Assert.Contains(branch.GetProperty("required").EnumerateArray(), name => name.GetString() == discriminator);
            JsonElement literal = tag.TryGetProperty("const", out JsonElement constant) ? constant : Assert.Single(tag.GetProperty("enum").EnumerateArray());
            found.Add(literal.GetRawText());
        }
        Assert.Equal(tags.Select(tag => JsonSerializer.Serialize(tag)).Order(StringComparer.Ordinal), found.Order(StringComparer.Ordinal));
        Assert.True(dialect != SchemaDialect.Generic);
    }

    private static IEnumerable<JsonElement> Branches(JsonElement schema)
    {
        if (schema.ValueKind == JsonValueKind.Object && schema.TryGetProperty("properties", out JsonElement wrapped) &&
            wrapped.TryGetProperty("value", out JsonElement envelope))
        {
            schema = envelope;
        }
        return schema.GetProperty("anyOf").EnumerateArray().Where(branch => branch.TryGetProperty("properties", out _));
    }

    [JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
    [JsonDerivedType(typeof(PolyCircle), "circle")]
    [JsonDerivedType(typeof(PolySquare), "square")]
    public abstract record PolyShape(string Label);

    public sealed record PolyCircle(string Label, double Radius) : PolyShape(Label);

    public sealed record PolySquare(string Label, double Side) : PolyShape(Label);

    public sealed record PolyHolder(PolyShape Shape);

    [JsonPolymorphic]
    [JsonDerivedType(typeof(CodedBin), 7)]
    [JsonDerivedType(typeof(CodedLot), 8)]
    public abstract record Coded;

    public sealed record CodedBin(string Code) : Coded;

    public sealed record CodedLot(int Count) : Coded;
}
