using System.Text.Json;

namespace Molde.Tests;

public sealed class SchemaValidatorTests
{
    // RFC 6901 sections 3–4: https://www.rfc-editor.org/rfc/rfc6901.html
    [Fact]
    public void ReportsEscapedInstanceAndKeywordPointers()
    {
        var validator = SchemaValidator.Parse("""
            {"properties":{"a/b~1":{"$ref":"#/$defs/int"}},"$defs":{"int":{"type":"integer"}}}
            """);
        ValidationError error = Assert.Single(validator.Validate("""{"a/b~1":"wrong"}"""));

        Assert.Equal("/a~1b~01", error.InstanceLocation);
        Assert.Equal("/$defs/int/type", error.KeywordLocation);
        Assert.Contains("integer", error.Message, StringComparison.Ordinal);
    }

    // Draft 2020-12 section 4.2: numbers are arbitrary-precision base-10 decimals.
    // https://json-schema.org/draft/2020-12/json-schema-core#section-4.2
    [Theory]
    [InlineData("""{"type":"integer"}""", "1e100000000000000000000", true)]
    [InlineData("""{"type":"integer"}""", "1e-100000000000000000000", false)]
    [InlineData("""{"type":"integer"}""", "-0.0e-100000000000000000000", true)]
    [InlineData("""{"maximum":9007199254740992}""", "9007199254740993", false)]
    [InlineData("""{"minimum":-1.2345678901234567890123456789}""", "-1.234567890123456789012345679", false)]
    [InlineData("""{"exclusiveMinimum":9e9999999999}""", "1e10000000000", true)]
    [InlineData("""{"exclusiveMaximum":1e-9999999999}""", "1e-10000000000", true)]
    [InlineData("""{"multipleOf":0.03}""", "0.000", true)]
    [InlineData("""{"multipleOf":0.03}""", "-6e10000000000", true)]
    [InlineData("""{"multipleOf":0.03}""", "2e10000000000", false)]
    [InlineData("""{"multipleOf":0.125}""", "0.375", true)]
    [InlineData("""{"multipleOf":1.25}""", "2.5", true)]
    [InlineData("""{"multipleOf":1.25}""", "2.4", false)]
    [InlineData("""{"multipleOf":1e10000000000}""", "1e9999999999", false)]
    [InlineData("""{"multipleOf":2}""", "0.2", false)]
    [InlineData("""{"const":1e10000000000}""", "10e9999999999", true)]
    [InlineData("""{"uniqueItems":true}""", "[1e10000000000,10e9999999999]", false)]
    [InlineData("""{"const":{"x":[1e10000000000],"y":2}}""", """{"y":2.0,"x":[10e9999999999]}""", true)]
    public void EvaluatesExactDecimalNumbers(string schema, string instance, bool expected)
    {
        Assert.Equal(expected, SchemaValidator.Parse(schema).Validate(instance).Count == 0);
    }

    // The draft meta-schema specifies keyword shapes, including in inactive branches.
    // https://json-schema.org/draft/2020-12/schema
    [Theory]
    [InlineData("null")]
    [InlineData("""{"type":"typo"}""")]
    [InlineData("""{"type":["string","string"]}""")]
    [InlineData("""{"type":[]}""")]
    [InlineData("""{"required":["x",4]}""")]
    [InlineData("""{"dependentRequired":{"x":["y","y"]}}""")]
    [InlineData("""{"multipleOf":0}""")]
    [InlineData("""{"minLength":-1}""")]
    [InlineData("""{"minItems":1.1}""")]
    [InlineData("""{"allOf":[]}""")]
    [InlineData("""{"prefixItems":true}""")]
    [InlineData("""{"$defs":true}""")]
    [InlineData("""{"if":true,"then":{"format":3}}""")]
    [InlineData("""{"description":null}""")]
    [InlineData("""{"examples":{}}""")]
    [InlineData("""{"deprecated":"yes"}""")]
    [InlineData("""{"minimum":"0"}""")]
    [InlineData("""{"enum":true}""")]
    [InlineData("""{"pattern":"("}""")]
    public void RejectsMalformedSchemas(string schema)
    {
        Assert.ThrowsAny<ArgumentException>(() => SchemaValidator.Parse(schema));
    }

    // Strict subset policy: unknown features must fail at schema load, even on an unused path.
    [Theory]
    [InlineData("""{"anyOf":[true,{"maximumTypo":0}]}""", "/anyOf/1/maximumTypo")]
    [InlineData("""{"$defs":{"unused":{"unevaluatedItems":false}}}""", "/$defs/unused/unevaluatedItems")]
    [InlineData("""{"$schema":"http://json-schema.org/draft-07/schema#"}""", "/$schema")]
    [InlineData("""{"$ref":"https://127.0.0.1/private"}""", "/$ref")]
    [InlineData("""{"$ref":"file:///private.json"}""", "/$ref")]
    [InlineData("""{"$ref":"#anchor"}""", "/$ref")]
    public void RejectsUnsupportedFeaturesBeforeValidation(string schema, string location)
    {
        var error = Assert.Throws<NotSupportedException>(() => SchemaValidator.Parse(schema));
        Assert.Contains(location, error.Message, StringComparison.Ordinal);
    }

    // RFC 6901 does not allow invalid tilde escapes or array indices with leading zeros.
    [Theory]
    [InlineData("""{"$ref":"#/$defs/missing","$defs":{}}""")]
    [InlineData("""{"$ref":"#/$defs/~2","$defs":{"~2":true}}""")]
    [InlineData("""{"$ref":"#/$defs/bad%","$defs":{"bad%":true}}""")]
    [InlineData("""{"$ref":"#/anyOf/00","anyOf":[true]}""")]
    [InlineData("""{"$ref":"#/default","default":{"type":"string"}}""")]
    [InlineData("""{"$ref":17}""")]
    public void RejectsInvalidOrNonSchemaReferenceTargets(string schema)
    {
        Assert.ThrowsAny<ArgumentException>(() => SchemaValidator.Parse(schema));
    }

    [Fact]
    public void RejectsDuplicatePropertiesInsteadOfChoosingAValue()
    {
        Assert.ThrowsAny<JsonException>(() => SchemaValidator.Parse("""{"type":"integer","type":"string"}"""));
        var validator = SchemaValidator.Parse("""{"properties":{"x":{"type":"string"}}}""");
        Assert.ThrowsAny<JsonException>(() => validator.Validate("""{"x":42,"x":"bypass"}"""));
    }

    [Fact]
    public void RejectsReferenceCyclesThatMakeNoProgress()
    {
        // A failed or successful result for a same-instance cycle would hide undefined validation.
        var validator = SchemaValidator.Parse("""{"$defs":{"cycle":{"$ref":"#"}},"not":{"$ref":"#/$defs/cycle"}}""");
        Assert.Throws<InvalidOperationException>(() => validator.Validate("0"));
    }

    [Fact]
    public void LimitsReferenceChainDepth()
    {
        // Flat declarations avoid the JSON parser depth limit while creating a deep evaluation stack.
        var definitions = Enumerable.Range(0, 300)
            .Select(index => FormattableString.Invariant($$""" "s{{index}}":{"$ref":"#/$defs/s{{index + 1}}"} """));
        string schema = $$"""{"$defs":{ {{string.Join(',', definitions)}},"s300":true},"$ref":"#/$defs/s0"}""";
        var validator = SchemaValidator.Parse(schema);
        Assert.Throws<InvalidOperationException>(() => validator.Validate("0"));
    }

    [Fact]
    public void TimesOutCatastrophicPatterns()
    {
        // Every partition of a long run of a's can be tried before the final character fails.
        var validator = SchemaValidator.Parse("""{"pattern":"^(a+)+$"}""");
        string payload = JsonSerializer.Serialize(new string('a', 8192) + "!");
        Assert.Throws<InvalidOperationException>(() => validator.Validate(payload));
    }

    [Fact]
    public void ReportsDictionaryAndArrayLocations()
    {
        var validator = SchemaValidator.Parse("""{"additionalProperties":{"items":{"type":"number"}}}""");
        ValidationError error = Assert.Single(validator.Validate("""{"sample":[0,"x"]}"""));
        Assert.Equal("/sample/1", error.InstanceLocation);
        Assert.Equal("/additionalProperties/items/type", error.KeywordLocation);
    }
}
