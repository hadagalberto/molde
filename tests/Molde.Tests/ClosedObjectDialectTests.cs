namespace Molde.Tests;

// Regression tests for objects that OpenAI and Anthropic close.
//
// Both providers require `additionalProperties: false` on every object and do not
// support `allOf` (OpenAI), `not`, `dependentRequired`, `dependentSchemas` or
// `if`/`then`/`else`. Molde drops those keywords and enforces them after the
// response. If a dropped keyword declares a property that the object itself does
// not list, the closed provider object can never contain that property, so
// every document that needs it fails post-validation. Such a schema must be
// rejected at compile time instead of being logged as PostValidation.
// https://developers.openai.com/api/docs/guides/structured-outputs#supported-schemas
// https://platform.claude.com/docs/en/build-with-claude/structured-outputs#json-schema-limitations
// https://json-schema.org/draft/2020-12/json-schema-core#section-10.3.2.3 (additionalProperties
// only considers properties and patternProperties of the same schema object)
public sealed class ClosedObjectDialectTests
{
    public static TheoryData<string, string> UndeclaredNames() => new()
    {
        { """{"type":"object","properties":{"k":{"type":"string"}},"allOf":[{"properties":{"a":{"type":"string"}},"required":["a"]}]}""", "/allOf" },
        { """{"type":"object","properties":{"k":{"type":"string"}},"required":["k"],"dependentSchemas":{"k":{"properties":{"b":{"type":"integer"}},"required":["b"]}}}""", "/dependentSchemas" },
        { """{"type":"object","properties":{"k":{"type":"string"}},"if":{"required":["k"]},"then":{"required":["b"]}}""", "/then" },
        { """{"type":"object","properties":{"k":{"type":"string"}},"dependentRequired":{"k":["b"]}}""", "/dependentRequired" },
        { """{"type":"object","properties":{"k":{"type":"string"}},"else":{"$ref":"#/$defs/extra"},"if":true,"$defs":{"extra":{"type":"object","properties":{"c":{"type":"string"}},"required":["c"]}}}""", "/else" },
        { """{"type":"object","properties":{"k":{"type":"string"}},"dependentSchemas":{"k":{"patternProperties":{"^x":{"type":"string"}}}}}""", "/dependentSchemas" },
        // Names are collected through nested applicators of the dropped keyword.
        { """{"type":"object","properties":{"k":{"type":"string"}},"if":{"required":["k"]},"then":{"anyOf":[{"properties":{"z":{"type":"string"}}},true]}}""", "/then" },
        { """{"type":"object","properties":{"k":{"type":"string"}},"if":{"required":["k"]},"then":{"allOf":[{"required":["z"]}]}}""", "/then" },
        { """{"type":"object","properties":{"k":{"type":"string"}},"dependentSchemas":{"k":{"if":{"required":["k"]},"else":{"required":["z"]}}}}""", "/dependentSchemas" },
        { """{"type":"object","properties":{"k":{"type":"string"}},"dependentSchemas":{"k":{"dependentSchemas":{"k":{"required":["z"]}}}}}""", "/dependentSchemas" },
        { """{"type":"object","properties":{"k":{"type":"string"}},"if":true,"then":{"dependentRequired":{"k":["z"]}}}""", "/then" },
    };

    [Theory]
    [MemberData(nameof(UndeclaredNames))]
    public void OpenAiRejectsDroppedKeywordsThatNameUndeclaredProperties(string schema, string keyword) =>
        AssertRejected(schema, keyword, SchemaDialect.OpenAIStrict);

    [Theory]
    [MemberData(nameof(UndeclaredNames))]
    public void AnthropicRejectsDroppedKeywordsThatNameUndeclaredProperties(string schema, string keyword) =>
        AssertRejected(schema, keyword, SchemaDialect.Anthropic);

    [Theory]
    [MemberData(nameof(UndeclaredNames))]
    public void OpenProviderObjectsStillCompileAndPostValidate(string schema, string keyword)
    {
        // Gemini does not close objects, so dropping the keyword only loosens the provider schema.
        // https://aistudio.google.com/docs/structured-output#json-schema-support
        CompiledSchema compiled = SchemaCompiler.Compile(schema, SchemaDialect.Gemini);
        Assert.Contains(compiled.Transforms, transform => transform.Path == keyword &&
            transform.SemanticImpact == SchemaSemanticImpact.PostValidation);
    }

    [Theory]
    [InlineData(SchemaDialect.OpenAIStrict)]
    [InlineData(SchemaDialect.Anthropic)]
    public void DroppedKeywordsOverDeclaredPropertiesRemainPostValidation(SchemaDialect dialect)
    {
        // Every name used by the dropped keywords is declared, so the closed object can still produce valid documents.
        const string schema = """
            {"type":"object","properties":{"k":{"type":"string"},"b":{"type":"integer"}},
             "dependentRequired":{"k":["b"]},"if":{"required":["k"]},"then":{"properties":{"b":{"minimum":1}}}}
            """;
        CompiledSchema compiled = SchemaCompiler.Compile(schema, dialect);
        Assert.Empty(compiled.Validate("""{"k":"x","b":1}"""));
        Assert.NotEmpty(compiled.Validate("""{"k":"x","b":0}"""));
    }

    private static void AssertRejected(string schema, string keyword, SchemaDialect dialect)
    {
        var error = Assert.Throws<NotSupportedException>(() => SchemaCompiler.Compile(schema, dialect));
        Assert.Contains($"'{keyword}'", error.Message, StringComparison.Ordinal);
    }
}
