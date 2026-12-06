using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;

namespace Molde.Tests;

public sealed class ProviderDialectTests
{
    [Fact]
    public void OpenAiPromotesADeclaredRootReferenceAndStillChecksItsTarget()
    {
        // Draft 2020-12 applies the target schema to the same root instance.
        // The strict provider requires a closed object with all properties required.
        // https://json-schema.org/draft/2020-12/json-schema-core#name-direct-references-with-ref
        // https://developers.openai.com/api/docs/guides/structured-outputs#supported-schemas
        var compiled = SchemaCompiler.Compile("""
            {"$schema":"https://json-schema.org/draft/2020-12/schema","$ref":"#/$defs/stock","$defs":{
              "stock":{"type":"object","properties":{"units":{"type":"integer"}},"required":["units"]}}}
            """, SchemaDialect.OpenAIStrict);
        AssertSchema("""{"type":"object","properties":{"units":{"type":"integer"}},"required":["units"],"additionalProperties":false}""", compiled);
        var declaration = Assert.Single(compiled.Transforms, change => change.Path == "/$schema");
        Assert.Equal("drop-keyword", declaration.Rule);
        Assert.Equal("https://json-schema.org/draft/2020-12/schema", declaration.Before?.GetString());
        Assert.Null(declaration.After);
        Assert.Empty(compiled.Validate("""{"units":2}"""));
        Assert.Equal("/units", Assert.Single(compiled.Validate("""{"units":"2"}""")).InstanceLocation);
    }

    [Theory]
    [InlineData(SchemaDialect.Gemini, "string")]
    [InlineData(SchemaDialect.GeminiResponseSchema, "STRING")]
    public void GeminiAppliesConstAlongsideEnumDuringPostValidation(SchemaDialect dialect, string type)
    {
        // Both assertions apply to the same instance under draft 2020-12. The
        // provider schema has one enum slot, so retain the enum and check const locally.
        // https://json-schema.org/draft/2020-12/json-schema-validation#name-const
        var compiled = SchemaCompiler.Compile("""{"type":"string","enum":["A7","B8"],"const":"A7"}""", dialect);
        AssertSchema($$"""{"type":"{{type}}","enum":["A7","B8"]}""", compiled);
        var constant = Assert.Single(compiled.Transforms, change => change.Path == "/const");
        Assert.Equal(SchemaSemanticImpact.PostValidation, constant.SemanticImpact);
        Assert.Empty(compiled.Validate("\"A7\""));
        Assert.Equal("/const", Assert.Single(compiled.Validate("\"B8\"")).KeywordLocation);
    }

    // OpenAI math tutor, checked 2026-12-04:
    // https://developers.openai.com/api/docs/guides/structured-outputs#examples
    [Fact]
    public void OpenAiMathTutorGolden()
    {
        const string expected = """
            {
              "type":"object",
              "properties":{
                "steps":{"type":"array","items":{
                  "type":"object",
                  "properties":{"explanation":{"type":"string"},"output":{"type":"string"}},
                  "required":["explanation","output"],"additionalProperties":false
                }},
                "final_answer":{"type":"string"}
              },
              "required":["steps","final_answer"],"additionalProperties":false
            }
            """;
        const string input = """
            {"type":"object","properties":{"steps":{"type":"array","items":{
              "type":"object","properties":{"explanation":{"type":"string"},"output":{"type":"string"}},
              "required":["explanation","output"]}},"final_answer":{"type":"string"}},"required":["steps","final_answer"]}
            """;
        var result = SchemaCompiler.Compile(input, SchemaDialect.OpenAIStrict);
        AssertSchema(expected, result);
        Assert.Empty(result.Validate("""{"steps":[{"explanation":"Combine terms","output":"2"}],"final_answer":"2"}"""));
        Assert.NotEmpty(result.Validate("""{"steps":[{"explanation":"Combine terms","output":"2","other":true}],"final_answer":"2"}"""));
    }

    // Explicit recursive linked-list schema, checked 2026-12-04:
    // https://developers.openai.com/api/docs/guides/structured-outputs#recursive-schemas-are-supported
    [Fact]
    public void OpenAiLinkedListGolden()
    {
        const string expected = """
            {
              "type":"object",
              "properties":{"linked_list":{"$ref":"#/$defs/linked_list_node"}},
              "$defs":{"linked_list_node":{
                "type":"object","properties":{
                  "value":{"type":"number"},
                  "next":{"anyOf":[{"$ref":"#/$defs/linked_list_node"},{"type":"null"}]}
                },"additionalProperties":false,"required":["next","value"]
              }},
              "additionalProperties":false,"required":["linked_list"]
            }
            """;
        var result = SchemaCompiler.Compile(expected, SchemaDialect.OpenAIStrict);
        AssertSchema(expected, result);
        Assert.Empty(result.Transforms);
        Assert.Empty(result.Validate("""{"linked_list":{"value":1,"next":{"value":2,"next":null}}}"""));
        Assert.NotEmpty(result.Validate("""{"linked_list":{"value":1,"next":{"value":"2","next":null}}}"""));
    }

    // The raw output_config.format.schema example, checked 2026-12-04:
    // https://platform.claude.com/docs/en/build-with-claude/structured-outputs
    [Fact]
    public void AnthropicJsonOutputGolden()
    {
        const string expected = """
            {
              "type":"object",
              "properties":{"name":{"type":"string"},"email":{"type":"string"},"plan_interest":{"type":"string"},"demo_requested":{"type":"boolean"}},
              "required":["name","email","plan_interest","demo_requested"],
              "additionalProperties":false
            }
            """;
        const string input = """
            {"type":"object","properties":{"name":{"type":"string"},"email":{"type":"string"},"plan_interest":{"type":"string"},"demo_requested":{"type":"boolean"}},
             "required":["name","email","plan_interest","demo_requested"]}
            """;
        var result = SchemaCompiler.Compile(input, SchemaDialect.Anthropic);
        AssertSchema(expected, result);
        Assert.Empty(result.Validate("""{"name":"Example","email":"synthetic@example.invalid","plan_interest":"demo","demo_requested":false}"""));
        Assert.NotEmpty(result.Validate("""{"name":"Example","email":"synthetic@example.invalid","plan_interest":"demo","demo_requested":"false"}"""));
    }

    // Strict tool use get_weather input_schema, checked 2026-12-04:
    // https://platform.claude.com/docs/en/agents-and-tools/tool-use/strict-tool-use
    [Fact]
    public void AnthropicToolGolden()
    {
        const string expected = """
            {
              "type":"object","properties":{
                "location":{"type":"string","description":"The city and state, e.g. San Francisco, CA"},
                "unit":{"type":"string","enum":["celsius","fahrenheit"],"description":"The unit of temperature, either 'celsius' or 'fahrenheit'"}
              },
              "required":["location"],"additionalProperties":false
            }
            """;
        var source = JsonNode.Parse(expected)!.AsObject();
        source.Remove("additionalProperties");
        var result = SchemaCompiler.Compile(source.ToJsonString(), SchemaDialect.AnthropicTool);
        AssertSchema(expected, result);
        Assert.Empty(result.Validate("""{"location":"Example City"}"""));
        Assert.NotEmpty(result.Validate("""{"location":"Example City","unit":"kelvin"}"""));
        Assert.Throws<NotSupportedException>(() => SchemaCompiler.Compile("""{"type":"string"}""", SchemaDialect.AnthropicTool));
    }

    // Gemini Recipe Extractor JavaScript schema, checked 2026-12-04:
    // https://aistudio.google.com/docs/structured-output#recipe
    [Fact]
    public void GeminiRecipeGolden()
    {
        const string expected = """
            {
              "type":"object",
              "properties":{
                "recipe_name":{"type":"string","description":"The name of the recipe."},
                "prep_time_minutes":{"type":"integer","description":"Optional time in minutes to prepare the recipe."},
                "ingredients":{"type":"array","items":{
                  "type":"object","properties":{
                    "name":{"type":"string","description":"Name of the ingredient."},
                    "quantity":{"type":"string","description":"Quantity of the ingredient, including units."}
                  },"required":["name","quantity"]
                }},
                "instructions":{"type":"array","items":{"type":"string"}}
              },
              "required":["recipe_name","ingredients","instructions"]
            }
            """;
        var result = SchemaCompiler.Compile(expected, SchemaDialect.Gemini);
        AssertSchema(expected, result);
        Assert.Empty(result.Transforms);
        Assert.Empty(result.Validate("""{"recipe_name":"Toast","ingredients":[{"name":"bread","quantity":"1 slice"}],"instructions":["Toast"]}"""));
        Assert.NotEmpty(result.Validate("""{"recipe_name":"Toast","ingredients":[{"name":"bread"}],"instructions":["Toast"]}"""));
    }

    // REST Schema object Type, nullable and int64 minItems, checked 2026-12-04:
    // https://aistudio.google.com/api-reference/generate-content#Resource:Schema
    [Fact]
    public void GeminiOpenApiUsesNullableAndRestFieldTypes()
    {
        var result = SchemaCompiler.Compile("""
            {"type":"array","minItems":1,"items":{"type":["string","null"]}}
            """, SchemaDialect.GeminiResponseSchema);
        AssertSchema("""{"type":"ARRAY","minItems":"1","items":{"type":"STRING","nullable":true}}""", result);
        Assert.Empty(result.Validate("""[null,"seed"]"""));
        Assert.NotEmpty(result.Validate("""[8]"""));
        Assert.NotEmpty(result.Validate("[]"));
    }

    // Direction enum from the Gemini REST Schema object, checked 2026-12-04:
    // https://aistudio.google.com/api-reference/generate-content#Resource:Schema
    [Fact]
    public void GeminiOpenApiDirectionGolden()
    {
        var result = SchemaCompiler.Compile("""
            {"type":"string","format":"enum","enum":["EAST","NORTH","SOUTH","WEST"]}
            """, SchemaDialect.GeminiResponseSchema);
        AssertSchema("""{"type":"STRING","format":"enum","enum":["EAST","NORTH","SOUTH","WEST"]}""", result);
        Assert.Empty(result.Validate("\"EAST\""));
        Assert.NotEmpty(result.Validate("\"UP\""));
    }

    // Ollama country format field, checked 2026-12-04:
    // https://docs.ollama.com/capabilities/structured-outputs
    [Fact]
    public void OllamaCountryGolden()
    {
        const string expected = """
            {"type":"object","properties":{"name":{"type":"string"},"capital":{"type":"string"},
             "languages":{"type":"array","items":{"type":"string"}}},"required":["name","capital","languages"]}
            """;
        var result = SchemaCompiler.Compile(expected, SchemaDialect.Ollama);
        AssertSchema(expected, result);
        Assert.Empty(result.Transforms);
        Assert.Empty(result.Validate("""{"name":"Canada","capital":"Ottawa","languages":["English","French"]}"""));
        Assert.NotEmpty(result.Validate("""{"name":"Canada","capital":"Ottawa","languages":"English"}"""));
    }

    // RFC 6901 escaping and the original pattern and minimum still apply to the response.
    // https://www.rfc-editor.org/rfc/rfc6901 and https://json-schema.org/draft/2020-12/json-schema-validation
    [Fact]
    public void AnthropicMovesConstraintsToPostValidationAndLogsTheirValues()
    {
        var result = SchemaCompiler.Compile("""
            {"type":"object","properties":{"a/b~":{"type":"string","pattern":"^(?!bad)[a-z]+$"},"count":{"type":"integer","minimum":2}},
             "required":["a/b~","count"]}
            """, SchemaDialect.Anthropic);
        AssertSchema("""
            {"type":"object","properties":{"a/b~":{"type":"string"},"count":{"type":"integer"}},"required":["a/b~","count"],"additionalProperties":false}
            """, result);
        var pattern = Assert.Single(result.Transforms, entry => entry.Path.EndsWith("/pattern", StringComparison.Ordinal));
        Assert.Equal("/properties/a~1b~0/pattern", pattern.Path);
        Assert.Equal("drop-keyword", pattern.Rule);
        Assert.Equal("^(?!bad)[a-z]+$", pattern.Before.GetValueOrDefault().GetString());
        Assert.Null(pattern.After);
        Assert.Equal(SchemaSemanticImpact.PostValidation, pattern.SemanticImpact);
        Assert.Empty(result.Validate("""{"a/b~":"good","count":2}"""));
        var errors = result.Validate("""{"a/b~":"bad","count":1}""");
        Assert.Collection(errors,
            error => Assert.Equal("/properties/a~1b~0/pattern", error.KeywordLocation),
            error => Assert.Equal("/properties/count/minimum", error.KeywordLocation));
    }

    // Gemini strips these lengths, while both constraints remain effective in draft 2020-12.
    // https://aistudio.google.com/docs/structured-output#limitations, checked 2026-12-04
    [Theory]
    [InlineData(SchemaDialect.Gemini)]
    [InlineData(SchemaDialect.GeminiResponseSchema)]
    public void GeminiEnforcesUnenforcedLengthsAndObjectClosureLocally(SchemaDialect dialect)
    {
        var result = SchemaCompiler.Compile("""
            {"type":"object","properties":{"code":{"type":"string","minLength":2}},"required":["code"],"additionalProperties":false}
            """, dialect);
        Assert.False(result.Schema.GetProperty("properties").GetProperty("code").TryGetProperty("minLength", out _));
        Assert.Empty(result.Validate("""{"code":"AB"}"""));
        Assert.NotEmpty(result.Validate("""{"code":"A"}"""));
        Assert.NotEmpty(result.Validate("""{"code":"AB","extra":true}"""));
    }

    // llama.cpp grammar cannot enforce uniqueItems, checked 2026-12-04:
    // https://github.com/ggml-org/llama.cpp/blob/master/grammars/README.md#json-schemas--gbnf
    [Fact]
    public void OllamaDefersUniqueItems()
    {
        var result = SchemaCompiler.Compile("""
            {"type":"array","items":{"type":"integer"},"uniqueItems":true}
            """, SchemaDialect.Ollama);
        AssertSchema("""{"type":"array","items":{"type":"integer"}}""", result);
        Assert.Equal(SchemaSemanticImpact.PostValidation, Assert.Single(result.Transforms).SemanticImpact);
        Assert.Empty(result.Validate("[1,2]"));
        Assert.Equal("/uniqueItems", Assert.Single(result.Validate("[1,1.0]")).KeywordLocation);
    }

    // llama.cpp documents integer bounds, anchored patterns and a separate number type.
    // https://github.com/ggml-org/llama.cpp/blob/master/grammars/README.md#json-schemas--gbnf, checked 2026-12-04.
    [Fact]
    public void OllamaKeepsIntegerBoundsAndDefersFractionalNumberBounds()
    {
        var result = SchemaCompiler.Compile("""
            {"type":"object","properties":{
              "age":{"type":"integer","minimum":0,"maximum":150},
              "quantity":{"type":"number","minimum":0.5},
              "code":{"type":"string","pattern":"^A[0-9]+$"}
            },"required":["age","quantity","code"]}
            """, SchemaDialect.Ollama);
        AssertSchema("""
            {"type":"object","properties":{
              "age":{"type":"integer","minimum":0,"maximum":150},
              "quantity":{"type":"number"},
              "code":{"type":"string","pattern":"^A[0-9]+$"}
            },"required":["age","quantity","code"]}
            """, result);
        Assert.Empty(result.Validate("""{"age":150,"quantity":0.5,"code":"A7"}"""));
        Assert.Equal("/properties/quantity/minimum",
            Assert.Single(result.Validate("""{"age":150,"quantity":0.25,"code":"A7"}""")).KeywordLocation);
        Assert.NotEmpty(result.Validate("""{"age":151,"quantity":0.5,"code":"B7"}"""));
    }

    // OpenAI requires all keys and uses null for optional fields; a null sentinel must
    // not satisfy a dependency on an absent value. Explicitly nullable values remain null.
    // https://developers.openai.com/api/docs/guides/structured-outputs#all-fields-must-be-required, checked 2026-12-04
    [Fact]
    public void OpenAiChecksWireShapeAndValidatesTheDecodedPayload()
    {
        var result = SchemaCompiler.Compile("""
            {"type":"object","properties":{"code":{"type":"string","enum":["A"]},"flag":{"type":["boolean","null"]}},
             "dependentRequired":{"flag":["code"]}}
            """, SchemaDialect.OpenAIStrict);
        AssertSchema("""
            {"type":"object","properties":{"code":{"type":["string","null"],"enum":["A",null]},"flag":{"type":["boolean","null"]}},
             "required":["code","flag"],"additionalProperties":false}
            """, result);
        Assert.Empty(result.Validate("""{"code":"A","flag":null}""", out JsonElement payload));
        Assert.Equal(JsonValueKind.Null, payload.GetProperty("flag").ValueKind);
        Assert.Equal("/dependentRequired/flag", Assert.Single(result.Validate("""{"code":null,"flag":true}""")).KeywordLocation);
        Assert.NotEmpty(result.Validate("""{"code":"A"}"""));
        Assert.NotEmpty(result.Validate("""{"code":"A","flag":null,"extra":0}"""));
        Assert.NotEmpty(result.Validate("""{"code":"B","flag":null}"""));
        var optional = SchemaCompiler.Compile("""{"type":"object","properties":{"code":{"type":"string"}}}""", SchemaDialect.OpenAIStrict);
        Assert.Empty(optional.Validate("""{"code":null}""", out payload));
        Assert.Equal(0, payload.GetPropertyCount());
    }

    [Fact]
    public void OpenAiUnwrapsScalarAndEnforcesDeferredBounds()
    {
        var result = SchemaCompiler.Compile("""{"type":"string","maxLength":2}""", SchemaDialect.OpenAIStrict);
        AssertSchema("""
            {"type":"object","properties":{"value":{"type":"string"}},"required":["value"],"additionalProperties":false}
            """, result);
        Assert.Empty(result.Validate("""{"value":"OK"}""", out JsonElement payload));
        Assert.Equal("OK", payload.GetString());
        Assert.Equal("/maxLength", Assert.Single(result.Validate("""{"value":"bad"}""")).KeywordLocation);
        Assert.NotEmpty(result.Validate("""{"value":"OK","extra":0}"""));
        Assert.NotEmpty(result.Validate("null"));
    }

    // The emitted anyOf accepts overlapping alternatives. Draft 2020-12 oneOf requires exactly one.
    // https://json-schema.org/draft/2020-12/json-schema-core#name-oneof
    [Theory]
    [InlineData(SchemaDialect.OpenAIStrict)]
    [InlineData(SchemaDialect.Anthropic)]
    [InlineData(SchemaDialect.Gemini)]
    [InlineData(SchemaDialect.GeminiResponseSchema)]
    [InlineData(SchemaDialect.Ollama)]
    public void RewrittenUnionPreservesExclusivity(SchemaDialect dialect)
    {
        var result = SchemaCompiler.Compile("""
            {"oneOf":[{"type":"integer"},{"type":"number"}]}
            """, dialect);
        JsonElement union = dialect == SchemaDialect.OpenAIStrict ? result.Schema.GetProperty("properties").GetProperty("value") : result.Schema;
        Assert.Equal(2, union.GetProperty("anyOf").GetArrayLength());
        Assert.Contains(result.Transforms, transform => transform.Rule == "one-of-to-any-of" &&
            transform.Path == "/oneOf" && transform.SemanticImpact == SchemaSemanticImpact.PostValidation);
        Assert.Empty(result.Validate(dialect == SchemaDialect.OpenAIStrict ? """{"value":2.5}""" : "2.5"));
        Assert.Equal("/oneOf", Assert.Single(result.Validate(dialect == SchemaDialect.OpenAIStrict ? """{"value":2}""" : "2")).KeywordLocation);
    }

    [Fact]
    public void OpenAiOnlyDecodesSentinelsFromMatchingUnionBranches()
    {
        // The left branch's optional code becomes a sentinel. The right branch accepts
        // null as data and requires code. A failed left branch must leave the right branch intact.
        var result = SchemaCompiler.Compile("""
            {"type":"array","items":{"anyOf":[
              {"type":"object","properties":{"kind":{"type":"string","const":"left"},"code":{"type":"string"}},"required":["kind"]},
              {"type":"object","properties":{"kind":{"type":"string","const":"right"},"code":{"type":["string","null"]}},"required":["kind","code"]}
            ]}}
            """, SchemaDialect.OpenAIStrict);
        Assert.Empty(result.Validate("""{"value":[{"kind":"left","code":null},{"kind":"right","code":null}]}""", out var payload));
        Assert.False(payload[0].TryGetProperty("code", out _));
        Assert.Equal(JsonValueKind.Null, payload[1].GetProperty("code").ValueKind);
        Assert.NotEmpty(result.Validate("""{"value":[{"kind":"right"}]}"""));
    }

    [Fact]
    public void OpenAiCanonicalizesTypeListsAndRejectsAmbiguousNonNullLists()
    {
        var result = SchemaCompiler.Compile("""
            {"type":["object"],"properties":{"code":{"type":["null","string"]}}}
            """, SchemaDialect.OpenAIStrict);
        AssertSchema("""
            {"type":"object","properties":{"code":{"type":["string","null"]}},"required":["code"],"additionalProperties":false}
            """, result);
        Assert.Empty(result.Validate("""{"code":null}"""));
        Assert.NotEmpty(result.Validate("""{"code":3}"""));
        Assert.Throws<NotSupportedException>(() => SchemaCompiler.Compile("""{"type":["number","string"]}""", SchemaDialect.OpenAIStrict));
    }

    // DataAnnotation StringLength is represented as maxLength. The new overload must
    // preserve the caller's camelCase options and validate the original string length.
    [Fact]
    public void DialectExporterKeepsSerializerOptionsAndExtractedAssertions()
    {
        var compiled = SchemaExporter.ExportForDialect(typeof(Label), SchemaDialect.Anthropic,
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        Assert.True(compiled.Schema.GetProperty("properties").TryGetProperty("stockCode", out JsonElement code));
        Assert.False(code.TryGetProperty("maxLength", out _));
        Assert.Empty(compiled.Validate("""{"stockCode":"AB"}"""));
        Assert.Equal("/properties/stockCode/maxLength",
            Assert.Single(compiled.Validate("""{"stockCode":"ABC"}""")).KeywordLocation);
    }

    [Fact]
    public void AnthropicToolsNarrowNullableObjectRootsAndKeepOptionalFields()
    {
        // Exported CLR roots are already non-null, so use a nullable object root directly.
        var tool = SchemaCompiler.Compile("""{"type":["object","null"],"properties":{"Code":{"type":["string","null"]}}}""",
            SchemaDialect.AnthropicTool);
        Assert.Equal("object", tool.Schema.GetProperty("type").GetString());
        Assert.Contains(tool.Transforms, transform => transform.Rule == "require-tool-object-root" &&
            transform.SemanticImpact == SchemaSemanticImpact.ProviderRestriction);
        Assert.Empty(tool.Validate("{}"));
        Assert.NotEmpty(tool.Validate("null"));
    }

    [Theory]
    [InlineData(SchemaDialect.GeminiResponseSchema)]
    [InlineData(SchemaDialect.Ollama)]
    public void InlinesReferencesAndChecksRefSiteAssertions(SchemaDialect dialect)
    {
        // Draft 2020-12 $ref siblings still apply; a nested definition name also
        // exercises JSON Pointer token escaping and URI percent decoding.
        var result = SchemaCompiler.Compile("""
            {"type":"object","$defs":{"a/b~é":{"type":"integer","description":"Base"}},"properties":{
              "n":{"$ref":"#/$defs/a~1b~0%C3%A9","description":"Use site","exclusiveMinimum":2}
            },"required":["n"]}
            """, dialect);
        Assert.False(result.Schema.TryGetProperty("$defs", out _));
        var n = result.Schema.GetProperty("properties").GetProperty("n");
        Assert.Equal("Use site", n.GetProperty("description").GetString());
        Assert.False(n.TryGetProperty("$ref", out _));
        Assert.Contains(result.Transforms, transform => transform.Rule == "inline-reference" && transform.Path == "/properties/n/$ref");
        Assert.Empty(result.Validate("""{"n":3}"""));
        Assert.Equal("/properties/n/exclusiveMinimum", Assert.Single(result.Validate("""{"n":2}""")).KeywordLocation);
    }

    [Theory]
    [InlineData(SchemaDialect.OpenAIStrict)]
    [InlineData(SchemaDialect.Anthropic)]
    [InlineData(SchemaDialect.Gemini)]
    public void HoistsNestedReferenceTargetsWithoutChangingPropertyNames(SchemaDialect dialect)
    {
        var result = SchemaCompiler.Compile("""
            {"type":"object","$defs":{"ref0":{"type":"number"}},"properties":{
              "value":{"$defs":{"a/b":{"type":"string","minLength":2}},"$ref":"#/properties/value/$defs/a~1b"}
            },"required":["value"]}
            """, dialect);
        var reference = result.Schema.GetProperty("properties").GetProperty("value").GetProperty("$ref").GetString()!;
        Assert.NotEqual("#/$defs/ref0", reference);
        Assert.Contains(result.Transforms, transform => transform.Rule == "hoist-reference-target");
        Assert.Empty(result.Validate("""{"value":"AB"}"""));
        Assert.Equal("/properties/value/$defs/a~1b/minLength", Assert.Single(result.Validate("""{"value":"A"}""")).KeywordLocation);
    }

    // Gemini discovery allows cyclic refs only through a non-required property.
    // https://generativelanguage.googleapis.com/$discovery/rest?version=v1beta, checked 2026-12-04.
    [Fact]
    public void GeminiAllowsOptionalRecursionAndRejectsRequiredCycles()
    {
        var optional = SchemaCompiler.Compile("""
            {"type":"object","properties":{"next":{"$ref":"#"}}}
            """, SchemaDialect.Gemini);
        Assert.Empty(optional.Validate("""{"next":{"next":{}}}"""));
        Assert.NotEmpty(optional.Validate("""{"next":{"next":5}}"""));
        Assert.Throws<NotSupportedException>(() => SchemaCompiler.Compile("""
            {"type":"object","properties":{"next":{"anyOf":[{"$ref":"#"},{"type":"null"}]}},"required":["next"]}
            """, SchemaDialect.Gemini));
    }

    [Theory]
    [InlineData(SchemaDialect.OpenAIStrict)]
    [InlineData(SchemaDialect.Anthropic)]
    [InlineData(SchemaDialect.Gemini)]
    [InlineData(SchemaDialect.GeminiResponseSchema)]
    [InlineData(SchemaDialect.Ollama)]
    public void RejectsReferenceCyclesThatNeverDescendIntoAnInstance(SchemaDialect dialect)
    {
        var error = Assert.Throws<NotSupportedException>(() => SchemaCompiler.Compile("""{"$ref":"#"}""", dialect));
        Assert.Contains("cycle", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void GeminiLimitsClosedTuplesWithoutBooleanItems()
    {
        // In draft 2020-12, items:false disallows all elements after the prefix.
        var result = SchemaCompiler.Compile("""
            {"type":"array","prefixItems":[{"type":"integer"},{"type":"string"}],"items":false}
            """, SchemaDialect.Gemini);
        AssertSchema("""{"type":"array","prefixItems":[{"type":"integer"},{"type":"string"}],"maxItems":2}""", result);
        Assert.Empty(result.Validate("""[1,"a"]"""));
        Assert.NotEmpty(result.Validate("""[1,"a",false]"""));
        Assert.NotEmpty(result.Validate("""[1,2]"""));
    }

    [Theory]
    [InlineData(SchemaDialect.Gemini, """{"enum":["seed"]}""")]
    [InlineData(SchemaDialect.GeminiResponseSchema, """{"type":"STRING","enum":["seed"]}""")]
    public void GeminiConvertsStringConstantsToEnums(SchemaDialect dialect, string expected)
    {
        // A one-element enum is equivalent to const under draft 2020-12.
        var result = SchemaCompiler.Compile("""{"const":"seed"}""", dialect);
        AssertSchema(expected, result);
        Assert.Empty(result.Validate("\"seed\""));
        Assert.Equal("/const", Assert.Single(result.Validate("\"other\"")).KeywordLocation);
    }

    [Theory]
    [InlineData(SchemaDialect.OpenAIStrict)]
    [InlineData(SchemaDialect.Anthropic)]
    [InlineData(SchemaDialect.GeminiResponseSchema)]
    public void RetainsSimplePatternsAndIgnoresKeywordsForOtherTypes(SchemaDialect dialect)
    {
        var result = SchemaCompiler.Compile("""
            {"type":"object","properties":{"x":{"type":"string","pattern":"^@[a-zA-Z0-9_]+$","minimum":2}},"required":["x"]}
            """, dialect);
        var schema = result.Schema.GetProperty("properties").GetProperty("x");
        Assert.Equal("^@[a-zA-Z0-9_]+$", schema.GetProperty("pattern").GetString());
        Assert.False(schema.TryGetProperty("minimum", out _));
        Assert.Contains(result.Transforms, transform => transform.Rule == "drop-inapplicable-keyword" && transform.SemanticImpact == SchemaSemanticImpact.None);
        Assert.Empty(result.Validate("""{"x":"@stage_1"}"""));
        Assert.NotEmpty(result.Validate("""{"x":"stage_1"}"""));
    }

    [Fact]
    public void AnthropicKeepsSimpleIntersectionsAndRejectsConflictingTypes()
    {
        var result = SchemaCompiler.Compile("""
            {"allOf":[{"type":"integer"},{"enum":[1,2]}]}
            """, SchemaDialect.Anthropic);
        Assert.Empty(result.Validate("1"));
        Assert.NotEmpty(result.Validate("3"));
        Assert.Throws<NotSupportedException>(() => SchemaCompiler.Compile("""
            {"allOf":[{"type":"integer"},{"type":"string"}]}
            """, SchemaDialect.Anthropic));
        Assert.Throws<NotSupportedException>(() => SchemaCompiler.Compile("""
            {"allOf":[{"enum":[1,2]},{"const":3}]}
            """, SchemaDialect.Anthropic));
    }

    [Fact]
    public void OpenApiRejectsReferenceExpansionBeyondTheBound()
    {
        // A linear reference chain consumes stack even when output depth stays flat.
        var definitions = new JsonObject();
        for (int index = 0; index < 260; index++)
        {
            definitions.Add($"d{index}", new JsonObject { ["$ref"] = $"#/$defs/d{index + 1}" });
        }
        definitions.Add("d260", new JsonObject { ["type"] = "string" });
        var schema = new JsonObject { ["$ref"] = "#/$defs/d0", ["$defs"] = definitions };
        CheckLimit(schema, SchemaDialect.GeminiResponseSchema, accepted: false, "256");
    }

    [Fact]
    public void OpenApiRejectsItemCountsOutsideTheRestInt64Domain()
    {
        var exception = Assert.Throws<NotSupportedException>(() => SchemaCompiler.Compile("""
            {"type":"array","items":{"type":"integer"},"minItems":9223372036854775808}
            """, SchemaDialect.GeminiResponseSchema));
        Assert.Contains("/minItems", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void GenericCompilationPreservesBooleanSchemaAndChecksDialectValues()
    {
        var compiled = SchemaCompiler.Compile("false", SchemaDialect.Generic);
        Assert.Equal(JsonValueKind.False, compiled.Schema.ValueKind);
        Assert.Empty(compiled.Transforms);
        Assert.NotEmpty(compiled.Validate("null"));
        Assert.Throws<ArgumentOutOfRangeException>(() => SchemaCompiler.Compile("false", (SchemaDialect)int.MaxValue));
    }

    // OpenAI supports recursive local references. Claude explicitly rejects recursive schemas.
    // https://developers.openai.com/api/docs/guides/structured-outputs#recursive-schemas-are-supported
    // https://platform.claude.com/docs/en/build-with-claude/structured-outputs#json-schema-limitations
    // Checked 2026-12-04.
    [Fact]
    public void ExportedRecursionPreservesReferencesAndValidatesNestedValues()
    {
        JsonTypeInfo info = new JsonSerializerOptions { TypeInfoResolver = new DefaultJsonTypeInfoResolver() }.GetTypeInfo(typeof(Tree));
        var result = SchemaExporter.ExportForDialect(info, SchemaDialect.OpenAIStrict);
        Assert.Contains("\"$ref\":\"#/$defs/", result.Schema.GetRawText(), StringComparison.Ordinal);
        Assert.Empty(result.Validate("""{"code":"A","children":[{"code":"B","children":[]}]}"""));
        Assert.NotEmpty(result.Validate("""{"code":"A","children":[{"code":1,"children":[]}]}"""));
        Assert.Throws<NotSupportedException>(() => SchemaExporter.ExportForDialect(info, SchemaDialect.Anthropic));
    }

    [Theory]
    [InlineData(SchemaDialect.OpenAIStrict)]
    [InlineData(SchemaDialect.Anthropic)]
    [InlineData(SchemaDialect.AnthropicTool)]
    public void ClosedObjectDialectsRejectTypedDictionaries(SchemaDialect dialect)
    {
        // Closing a dictionary would remove every arbitrary key and defeat its value schema.
        var error = Assert.Throws<NotSupportedException>(() => SchemaExporter.ExportForDialect(typeof(Dictionary<string, int>), dialect));
        Assert.Contains("/additionalProperties", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(SchemaDialect.OpenAIStrict)]
    [InlineData(SchemaDialect.Anthropic)]
    [InlineData(SchemaDialect.Gemini)]
    [InlineData(SchemaDialect.GeminiResponseSchema)]
    [InlineData(SchemaDialect.Ollama)]
    public void RejectsUnsafeOrUnvalidatedSchemaInput(SchemaDialect dialect)
    {
        // Draft 2020-12 references can address external resources; the supported subset is local.
        Assert.Throws<NotSupportedException>(() => SchemaCompiler.Compile("""{"$ref":"https://example.invalid/schema"}""", dialect));
        Assert.Throws<NotSupportedException>(() => SchemaCompiler.Compile("""{"type":"object","unevaluatedProperties":false}""", dialect));
        Assert.Throws<JsonException>(() => SchemaCompiler.Compile("""{"type":"object","type":"string"}""", dialect));
        Assert.Throws<JsonException>(() => SchemaCompiler.Compile("""{"type":"object"}""", dialect).Validate("""{"a":0,"a":1}"""));
    }

    // OpenAI Structured Outputs size limits, checked 2026-12-04:
    // https://developers.openai.com/api/docs/guides/structured-outputs#supported-schemas
    [Theory]
    [InlineData(5000, true)]
    [InlineData(5001, false)]
    public void OpenAiPropertyCountBoundary(int count, bool accepted)
    {
        var properties = new JsonObject();
        for (int i = 0; i < count; i++)
        {
            properties.Add(i.ToString(CultureInfo.InvariantCulture), new JsonObject { ["type"] = "string" });
        }
        CheckLimit(new JsonObject { ["type"] = "object", ["properties"] = properties },
            SchemaDialect.OpenAIStrict, accepted, "5000");
    }

    [Theory]
    [InlineData(10, true)]
    [InlineData(11, false)]
    public void OpenAiNestingBoundaryIncludesReferenceTargets(int depth, bool accepted)
    {
        var definitions = new JsonObject();
        for (int i = 1; i < depth; i++)
        {
            var next = i + 1 < depth ? new JsonObject { ["$ref"] = $"#/$defs/d{i + 1}" } : null;
            definitions.Add($"d{i}", NestedObject(next));
        }
        var schema = NestedObject(new JsonObject { ["$ref"] = "#/$defs/d1" });
        schema.Add("$defs", definitions);
        CheckLimit(schema, SchemaDialect.OpenAIStrict, accepted, "10");
    }

    [Theory]
    [InlineData(1000, true)]
    [InlineData(1001, false)]
    public void OpenAiTotalEnumBoundary(int count, bool accepted)
    {
        var choices = new JsonArray();
        for (int i = 0; i < count; i++)
        {
            choices.Add((JsonNode?)JsonValue.Create(i));
        }
        CheckLimit(NestedObject(new JsonObject { ["type"] = "integer", ["enum"] = choices }),
            SchemaDialect.OpenAIStrict, accepted, "1000");
    }

    [Fact]
    public void OpenAiCountsEnumValuesAcrossProperties()
    {
        var properties = new JsonObject();
        foreach (string name in new[] { "a", "b" })
        {
            var choices = new JsonArray([.. Enumerable.Range(0, 501).Select(value => JsonValue.Create(value))]);
            properties.Add(name, new JsonObject { ["type"] = "integer", ["enum"] = choices });
        }
        CheckLimit(new JsonObject { ["type"] = "object", ["properties"] = properties },
            SchemaDialect.OpenAIStrict, accepted: false, "1000");
    }

    [Theory]
    [InlineData(120000, true)]
    [InlineData(120001, false)]
    public void OpenAiTotalStringLengthBoundary(int length, bool accepted)
    {
        var properties = new JsonObject { [new string('a', length)] = new JsonObject { ["type"] = "boolean" } };
        CheckLimit(new JsonObject { ["type"] = "object", ["properties"] = properties },
            SchemaDialect.OpenAIStrict, accepted, "120000");
    }

    [Theory]
    [InlineData(15000, true)]
    [InlineData(15001, false)]
    public void OpenAiStringEnumLengthBoundary(int length, bool accepted)
    {
        var choices = new JsonArray();
        for (int i = 0; i < 250; i++)
        {
            choices.Add((JsonNode?)JsonValue.Create(i.ToString("D3", CultureInfo.InvariantCulture).PadRight(59, 'a')));
        }
        choices.Add((JsonNode?)JsonValue.Create(new string('b', length - (250 * 59))));
        CheckLimit(NestedObject(new JsonObject { ["type"] = "string", ["enum"] = choices }),
            SchemaDialect.OpenAIStrict, accepted, "15000");
    }

    // Claude's limits apply to all optional parameters and union-typed parameters.
    // https://platform.claude.com/docs/en/build-with-claude/structured-outputs#schema-complexity-limits, checked 2026-12-04
    [Theory]
    [InlineData(24, false, true)]
    [InlineData(25, false, false)]
    [InlineData(16, true, true)]
    [InlineData(17, true, false)]
    public void AnthropicParameterBoundaries(int count, bool unions, bool accepted)
    {
        var properties = new JsonObject();
        var required = new JsonArray();
        for (int i = 0; i < count; i++)
        {
            string name = i.ToString(CultureInfo.InvariantCulture);
            properties.Add(name, new JsonObject { ["type"] = unions ? new JsonArray("string", "null") : JsonValue.Create("string") });
            if (unions)
            {
                required.Add((JsonNode?)JsonValue.Create(name));
            }
        }
        CheckLimit(new JsonObject { ["type"] = "object", ["properties"] = properties, ["required"] = required },
            SchemaDialect.Anthropic, accepted, unions ? "16" : "24");
    }

    private static void CheckLimit(JsonObject schema, SchemaDialect dialect, bool accepted, string limit)
    {
        if (accepted)
        {
            Assert.Equal(dialect, SchemaCompiler.Compile(schema.ToJsonString(), dialect).Dialect);
        }
        else
        {
            var error = Assert.Throws<NotSupportedException>(() => SchemaCompiler.Compile(schema.ToJsonString(), dialect));
            Assert.Contains(limit, error.Message, StringComparison.Ordinal);
        }
    }

    private static JsonObject NestedObject(JsonObject? child) => child is null
        ? new JsonObject { ["type"] = "object" }
        : new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject { ["child"] = child },
            ["required"] = new JsonArray("child"),
        };

    private static void AssertSchema(string expected, CompiledSchema result) =>
        Assert.True(JsonElement.DeepEquals(JsonElement.Parse(expected), result.Schema), result.Schema.GetRawText());

    public sealed record Tree(string code, Tree[] children);
    public sealed record Label([property: StringLength(2)] string StockCode);
    public sealed record TreeWithOptionalCode
    {
        public string? Code { get; init; }
    }
}
