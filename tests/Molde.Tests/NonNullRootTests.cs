using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.AI;
using Molde.Extensions.AI;

namespace Molde.Tests;

// Regression tests for the root of an exported reference type.
//
// The .NET 10 schema exporter cannot see the nullability annotation of a type
// argument, so it marks every reference-type root as nullable. A structured-output
// request for T asks for a T: Microsoft.Extensions.AI's own exporter
// (AIJsonUtilities.CreateJsonSchema and ChatResponseFormat.ForJsonSchema<T>) emits
// `"type":"object"` for a record root while keeping a `Next?` property nullable.
// https://learn.microsoft.com/dotnet/standard/serialization/system-text-json/extract-schema
// https://learn.microsoft.com/dotnet/api/microsoft.extensions.ai.aijsonutilities.createjsonschema
// OpenAI requires an object root, so a nullable root forced a `value` envelope
// around every CLR class and allowed `{"value":null}` as a successful response.
// https://developers.openai.com/api/docs/guides/structured-outputs#supported-schemas
public sealed class NonNullRootTests
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerOptions.Default)
    {
        TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
    };

    [Fact]
    public void ReferenceTypeRootRejectsNullAndKeepsNullableMembers()
    {
        JsonObject schema = SchemaExporter.Export(typeof(Link), Options);
        string text = schema.ToJsonString();
        var oracle = Json.Schema.JsonSchema.FromText(text);
        var validator = SchemaValidator.Parse(text);
        foreach ((string document, bool valid) in new[]
        {
            ("null", false),
            ("""{"Code":"A7","Next":null}""", true),
            ("""{"Code":"A7","Next":{"Code":"B8","Next":null}}""", true),
            ("""{"Code":"A7","Next":{"Code":7,"Next":null}}""", false),
        })
        {
            Assert.Equal(valid, oracle.Evaluate(JsonElement.Parse(document)).IsValid);
            Assert.Equal(valid, validator.Validate(document).Count == 0);
        }
    }

    [Fact]
    public void UntypedObjectRootStillRejectsNull()
    {
        // Molde requests a non-null T (SPEC.md), even though System.Object can
        // represent any non-null JSON value. Draft 2020-12 expresses this using not.
        // https://json-schema.org/draft/2020-12/json-schema-core#section-10.2.1.4
        var validator = SchemaValidator.Parse(SchemaExporter.Export(typeof(object), Options).ToJsonString());
        Assert.Empty(validator.Validate("{}"));
        Assert.Empty(validator.Validate("17"));
        Assert.NotEmpty(validator.Validate("null"));
    }

    [Fact]
    public void ValueTypeRootsKeepTheirNullability()
    {
        // Nullable<T> is an explicit request for an optional value.
        var validator = SchemaValidator.Parse(SchemaExporter.Export(typeof(int?), Options).ToJsonString());
        Assert.Empty(validator.Validate("null"));
        Assert.Empty(validator.Validate("4"));
    }

    [Fact]
    public void ValueTypeRootWithReferencesKeepsTheExporterContract()
    {
        // A struct root is never null, so the exporter's root is reused through a reference.
        JsonObject schema = SchemaExporter.Export(typeof(Chain), Options);
        string text = schema.ToJsonString();
        Assert.Equal("#/$defs/root", schema["$ref"]!.GetValue<string>());
        var oracle = Json.Schema.JsonSchema.FromText(text);
        var validator = SchemaValidator.Parse(text);
        foreach ((string document, bool valid) in new[]
        {
            ("null", false),
            ("""{"Head":{"Code":"A7","Next":null}}""", true),
            ("""{"Head":{"Code":"A7","Next":{"Code":3,"Next":null}}}""", false),
        })
        {
            Assert.Equal(valid, oracle.Evaluate(JsonElement.Parse(document)).IsValid);
            Assert.Equal(valid, validator.Validate(document).Count == 0);
        }
    }

    [Fact]
    public void OpenAiSendsAClassRootWithoutAnEnvelope()
    {
        CompiledSchema compiled = SchemaExporter.ExportForDialect(typeof(Link), SchemaDialect.OpenAIStrict, Options);
        Assert.DoesNotContain(compiled.Transforms, transform => transform.Rule == "wrap-root");
        Assert.Equal("object", compiled.Schema.GetProperty("type").GetString());
        Assert.Empty(compiled.Validate("""{"Code":"A7","Next":{"Code":"B8","Next":null}}"""));
        Assert.NotEmpty(compiled.Validate("null"));
    }

    [Fact]
    public void GeneratedRootRejectsNull()
    {
        // The generator mirrors the runtime exporter so both contracts agree.
        var validator = SchemaValidator.Parse(GeneratedNode.MoldeContract.SchemaJson);
        Assert.NotEmpty(validator.Validate("null"));
        Assert.Empty(validator.Validate("""{"id":1,"child":{"id":2,"child":null}}"""));
        Assert.Empty(GeneratedNode.MoldeContract.Compile(SchemaDialect.OpenAIStrict).Validate("""{"id":1,"child":null}"""));
    }

    [Theory]
    [InlineData("OpenAI", """{"value":null}""")]
    [InlineData("OpenAI", "null")]
    [InlineData("anthropic", "null")]
    [InlineData(null, "null")]
    public async Task NullResponseForAClassIsNotASuccess(string? provider, string text)
    {
        using var client = new ScriptedChatClient(provider,
            [new ChatResponse(new ChatMessage(ChatRole.Assistant, text)) { FinishReason = ChatFinishReason.Stop }]);
        var result = await client.GetResponseAsync([new(ChatRole.User, "Name the stock code.")],
            (JsonTypeInfo<Code>)Options.GetTypeInfo(typeof(Code)), cancellationToken: TestContext.Current.CancellationToken);
        Assert.False(result.Success);
        Assert.Null(result.Value);
    }

    public sealed record Link(string Code, Link? Next);

    public sealed record Code(string Sku);

    public readonly record struct Chain(Link Head);
}
