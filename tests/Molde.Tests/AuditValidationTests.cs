using System.Globalization;
using System.Text.Json;

namespace Molde.Tests;

public sealed class AuditValidationTests
{
    [Theory]
    [InlineData("\"\\uD83D\"")]
    [InlineData("{\"unused\":[\"\\uDE80\"]}")]
    [InlineData("{\"\\uD83D\":0}")]
    public void UnpairedSurrogateCannotPassAnUnconstrainedSchema(string json)
    {
        // RFC 8259 sections 8.2 and 9 allow parsers to require Unicode interoperability.
        // https://www.rfc-editor.org/rfc/rfc8259#section-8.2
        var validator = SchemaValidator.Parse("true");
        Assert.Empty(validator.Validate("""{"\uD83D\uDE80":["\uD83D\uDE80"]}"""));
        Assert.Throws<JsonException>(() => validator.Validate(json));
    }

    [Theory]
    [InlineData(0xD83D)]
    [InlineData(0xDE80)]
    public void RejectsInvalidUtf16InTheInputString(int codeUnit)
    {
        // RFC 8259 section 8.2 identifies lone surrogates as non-interoperable.
        // https://www.rfc-editor.org/rfc/rfc8259#section-8.2
        var validator = SchemaValidator.Parse("true");
        Assert.Empty(validator.Validate("\"🚀\""));
        Assert.Throws<JsonException>(() => validator.Validate($"\"{(char)codeUnit}\""));
    }

    [Fact]
    public void RejectsMalformedUnicodeInUnusedSchemaAnnotations()
    {
        // The same RFC 8259 Unicode policy applies to schemas and instances.
        // https://www.rfc-editor.org/rfc/rfc8259#section-8.2
        Assert.Throws<JsonException>(() => SchemaValidator.Parse("""{"default":{"unused":"\uD83D"}}"""));
    }

    [Fact]
    public void SharedReferenceEvaluationHasAWorkLimit()
    {
        // Every allOf branch applies to the same instance. A short chain with
        // two uses at each level grows geometrically, despite its shallow stack.
        // https://json-schema.org/draft/2020-12/json-schema-core#section-10.2.1.1
        Assert.Empty(SchemaValidator.Parse(CreateSchema(6)).Validate("7"));
        Assert.NotEmpty(SchemaValidator.Parse(CreateSchema(6)).Validate("\"7\""));
        var validator = SchemaValidator.Parse(CreateSchema(16));
        var failure = Assert.Throws<InvalidOperationException>(() => validator.Validate("7"));
        Assert.Contains("evaluation work limit", failure.Message, StringComparison.Ordinal);

        static string CreateSchema(int levels)
        {
            var definitions = Enumerable.Range(1, levels).Select(index =>
                FormattableString.Invariant($$""" "s{{index}}":{"allOf":[{"$ref":"#/$defs/s{{index - 1}}"},{"$ref":"#/$defs/s{{index - 1}}"}]} """));
            return FormattableString.Invariant($$"""{"$defs":{"s0":{"type":"integer"},{{string.Join(',', definitions)}}},"$ref":"#/$defs/s{{levels}}"}""");
        }
    }

    [Fact]
    public void ProviderInspectionBoundsReferenceHopsInsideDroppedKeywords()
    {
        // The reference target stays within this schema. Dropping a conditional
        // must not bypass the documented provider reference-traversal limit.
        // https://json-schema.org/draft/2020-12/json-schema-core#section-8.2.3.1
        var result = SchemaCompiler.Compile(CreateSchema(8), SchemaDialect.OpenAIStrict);
        Assert.Empty(result.Validate("""{"code":"A"}"""));
        Assert.NotEmpty(result.Validate("""{"code":"B"}"""));
        var failure = Assert.Throws<NotSupportedException>(() =>
            SchemaCompiler.Compile(CreateSchema(256), SchemaDialect.OpenAIStrict));
        Assert.Contains("Reference traversal", failure.Message, StringComparison.Ordinal);

        static string CreateSchema(int levels)
        {
            var definitions = Enumerable.Range(1, levels).Select(index =>
                FormattableString.Invariant($$""" "s{{index}}":{"$ref":"#/then/$defs/s{{index - 1}}"} """));
            return FormattableString.Invariant($$"""
                {"type":"object","properties":{"code":{"type":"string"} },"required":["code"],
                 "if":true,"then":{"$ref":"#/then/$defs/s{{levels}}","$defs":{
                 "s0":{"properties":{"code":{"const":"A"} } },{{string.Join(',', definitions)}} } } }
                """);
        }
    }

    [Fact]
    public void StreamEarlyChecksVisitSharedRulesOncePerInstanceLocation()
    {
        // Both allOf branches require the same recursive property. They apply
        // the same assertion to each child, so early checks need it only once.
        // https://json-schema.org/draft/2020-12/json-schema-core#section-10.2.1.1
        const string schema = """
            {"$ref":"#/$defs/node","$defs":{
              "node":{"type":"object","allOf":[
                {"properties":{"child":{"$ref":"#/$defs/node"}}},
                {"properties":{"child":{"$ref":"#/$defs/node"}}} ]}}}
            """;
        var validator = SchemaValidator.Parse(schema);
        var parser = new StreamParser(validator, new());
        string start = string.Concat(Enumerable.Repeat("{\"child\":", 12));
        long before = GC.GetAllocatedBytesForCurrentThread();
        parser.Append(start, TestContext.Current.CancellationToken);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Null(parser.Error);
        // Each child adds only the two incoming references and their three
        // distinct shared rules. Even a 1 KiB allocation per rule fits here.
        Assert.InRange(allocated, 1, 75 * 1024);
        parser.Append("false", TestContext.Current.CancellationToken);
        Assert.Equal("/$defs/node/type", parser.Error?.KeywordLocation);
    }

    [Fact]
    public void UniqueItemsAllocationsGrowWithDistinctValuesRatherThanPairs()
    {
        // These integer ids are unique by construction. Adding the first id back
        // in decimal notation must fail even with reordered object members.
        // https://json-schema.org/draft/2020-12/json-schema-core#section-4.2.2
        // https://json-schema.org/draft/2020-12/json-schema-validation#section-6.4.3
        var validator = SchemaValidator.Parse("""{"uniqueItems":true}""");
        long smaller = Measure(128);
        long larger = Measure(256);
        Assert.InRange(larger, 1, smaller * 3);

        string invalid = Values(256)[..^1] + ", {\"flag\":true,\"id\":0.0}]";
        var duplicate = Assert.Single(validator.Validate(invalid));
        Assert.Equal("/256", duplicate.InstanceLocation);
        Assert.Equal("/uniqueItems", duplicate.KeywordLocation);

        long Measure(int count)
        {
            string json = Values(count);
            long before = GC.GetAllocatedBytesForCurrentThread();
            var errors = validator.Validate(json);
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.Empty(errors);
            return allocated;
        }

        static string Values(int count) => "[" + string.Join(',', Enumerable.Range(0, count).Select(index =>
            $$"""{"id":{{index.ToString(CultureInfo.InvariantCulture)}},"flag":true}""")) + "]";
    }
}
