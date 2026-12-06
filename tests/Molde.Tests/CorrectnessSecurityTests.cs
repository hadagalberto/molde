using System.Globalization;

namespace Molde.Tests;

public sealed class CorrectnessSecurityTests
{
    [Fact]
    public void NonmatchingPropertyPatternsConsumeEvaluationWork()
    {
        // Draft 2020-12 requires checking each name against each pattern, even
        // when no subschema is applied. 320 squared exceeds the work budget.
        // https://json-schema.org/draft/2020-12/json-schema-core#name-patternproperties
        string patterns = string.Join(',', Enumerable.Range(0, 320).Select(i => FormattableString.Invariant($"\"^never{i}$\":true")));
        var validator = SchemaValidator.Parse("{\"patternProperties\":{" + patterns + "}}");
        Assert.Empty(validator.Validate(ObjectWithMembers(8)));
        Assert.Throws<InvalidOperationException>(() => validator.Validate(ObjectWithMembers(320)));

        var parser = new StreamParser(validator, new());
        parser.Append(ObjectWithMembers(8).AsSpan(), TestContext.Current.CancellationToken);
        parser.Finish();
        Assert.Null(parser.Error);
        var oversized = new StreamParser(validator, new());
        // The opening brace and member names are checked before the root closes.
        string instance = ObjectWithMembers(320);
        Assert.Throws<InvalidOperationException>(() => oversized.Append(instance.AsSpan(0, instance.Length - 1),
            TestContext.Current.CancellationToken));
    }

    [Fact]
    public void RepeatedRequiredChecksConsumeEvaluationWork()
    {
        // Each application must check all 256 names. Reusing the same schema
        // location 400 times exceeds 100,000 checks with every name present.
        string names = string.Join(',', Enumerable.Range(0, 256).Select(i => FormattableString.Invariant($"\"member{i}\"")));
        string branches = string.Join(',', Enumerable.Repeat("""{"$ref":"#/$defs/check"}""", 400));
        string definitions = "\"$defs\":{\"check\":{\"required\":[" + names + "]}}";
        Assert.Empty(SchemaValidator.Parse("{" + definitions + ",\"$ref\":\"#/$defs/check\"}").Validate(ObjectWithMembers(256)));
        var validator = SchemaValidator.Parse("{" + definitions + ",\"allOf\":[" + branches + "]}");
        Assert.Throws<InvalidOperationException>(() => validator.Validate(ObjectWithMembers(256)));
    }

    [Fact]
    public void InlineProviderReferencesBoundRetainedSnapshots()
    {
        // Each enclosing reference logs the expanded leaf in its transform.
        // Eighty copies of 256 KiB exceed the 16 MiB snapshot budget although
        // the source and emitted schema each contain the annotation only once.
        var leaf = "\"leaf\":{\"type\":\"string\",\"description\":\"" + new string('x', 256 * 1024) + "\"}";
        string aliases = string.Join(',', Enumerable.Range(0, 80).Select(i => FormattableString.Invariant(
            $"\"alias{i}\":{{\"$ref\":\"#/$defs/{(i == 0 ? "leaf" : "alias" + (i - 1).ToString(CultureInfo.InvariantCulture))}\"}}")));
        string source = "{\"$defs\":{" + leaf + "," + aliases + "},\"$ref\":\"#/$defs/";
        var small = SchemaCompiler.Compile(source + "alias0\"}", SchemaDialect.Ollama);
        Assert.Equal("string", small.Schema.GetProperty("type").GetString());
        Assert.Empty(small.Validate("\"value\""));
        var error = Assert.Throws<NotSupportedException>(() => SchemaCompiler.Compile(source + "alias79\"}", SchemaDialect.Ollama));
        Assert.Contains("snapshot", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ExactDecimalAssertionsAgreeWithScaledIntegerArithmetic()
    {
        // At a common power of ten, comparing the signed coefficients orders
        // the decimals, and divisibility is the integer remainder test.
        // https://json-schema.org/draft/2020-12/json-schema-validation#name-multipleof
        var random = new Random(64103);
        for (int iteration = 0; iteration < 120; iteration++)
        {
            long divisor = random.Next(1, 81);
            int divisorScale = random.Next(5);
            long bound = random.Next(-250, 251);
            int boundScale = random.Next(5);
            long value = random.Next(-250, 251);
            int valueScale = random.Next(5);
            var validator = SchemaValidator.Parse(FormattableString.Invariant(
                $"{{\"multipleOf\":{divisor}e-{divisorScale},\"minimum\":{bound}e-{boundScale}}}"));
            var locations = validator.Validate(FormattableString.Invariant($"{value}e-{valueScale}"))
                .Select(error => error.KeywordLocation).ToArray();
            long scaled = Scale(value, valueScale);
            Assert.Equal(scaled % Scale(divisor, divisorScale) != 0, locations.Contains("/multipleOf"));
            Assert.Equal(scaled < Scale(bound, boundScale), locations.Contains("/minimum"));
        }

        static long Scale(long coefficient, int scale)
        {
            for (int i = scale; i < 4; i++)
            {
                coefficient *= 10;
            }
            return coefficient;
        }
    }

    private static string ObjectWithMembers(int count) => "{" + string.Join(',', Enumerable.Range(0, count)
        .Select(i => FormattableString.Invariant($"\"member{i}\":null"))) + "}";
}
