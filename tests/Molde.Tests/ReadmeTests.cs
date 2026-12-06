using System.Text.Json;
using Microsoft.Extensions.AI;
using Molde.Examples;

namespace Molde.Tests;

public sealed class ReadmeTests
{
    [Fact]
    public void EveryDocumentationCodeFenceHasAnExecutionTest()
    {
        var expected = new Dictionary<string, int>(StringComparer.Ordinal)
        {
            ["README.md"] = 4,
            ["README.pt-BR.md"] = 4,
            ["chat.md"] = 2,
            ["cli.md"] = 2,
            ["dialects.md"] = 2,
            ["generator.md"] = 2,
            ["streaming.md"] = 2,
        };
        string[] documents =
        [
            Path.Combine(AppContext.BaseDirectory, "CONTRIBUTING.md"),
            Path.Combine(AppContext.BaseDirectory, "README.md"),
            Path.Combine(AppContext.BaseDirectory, "README.pt-BR.md"),
            .. Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "docs"), "*.md"),
        ];
        var actual = documents.Select(path => (Name: Path.GetFileName(path),
                Count: File.ReadLines(path).Count(line => line.TrimStart().StartsWith("```", StringComparison.Ordinal) ||
                    line.TrimStart().StartsWith("~~~", StringComparison.Ordinal))))
            .Where(document => document.Count > 0)
            .ToDictionary(document => document.Name, document => document.Count, StringComparer.Ordinal);
        Assert.Equal(expected.OrderBy(pair => pair.Key, StringComparer.Ordinal), actual.OrderBy(pair => pair.Key, StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("README.md")]
    [InlineData("README.pt-BR.md")]
    public void ReadmeExampleMatchesCompiledSourceAndRuns(string readme)
    {
        AssertCompiledExamples(readme, "StockExample.cs", "GeneratorExample.cs");

        // The example record requires a string code and an integer Units parameter.
        // https://learn.microsoft.com/dotnet/standard/serialization/system-text-json/extract-schema
        Assert.Empty(StockExample.Validate("""{"code":"A7","units":2}"""));
        Assert.Equal("/required", Assert.Single(StockExample.Validate("""{"code":"A7"}""")).KeywordLocation);
        Assert.NotEmpty(StockExample.Validate("""{"Code":"A7","units":2}"""));
        ValidationError error = Assert.Single(StockExample.Validate("""{"code":"A7","units":"2"}"""));
        Assert.Equal("/units", error.InstanceLocation);
        Assert.Equal("/properties/units/type", error.KeywordLocation);
    }

    [Theory]
    [InlineData("README.md")]
    [InlineData("README.pt-BR.md")]
    [InlineData("docs/generator.md")]
    public async Task GeneratorExampleMatchesCompiledSourceAndRuns(string document)
    {
        if (document.EndsWith("generator.md", StringComparison.Ordinal))
        {
            AssertCompiledExamples(Path.Combine("docs", "generator.md"), "GeneratorExample.cs");
        }
        else
        {
            AssertCompiledExamples(document, "StockExample.cs", "GeneratorExample.cs");
        }

        // StringLength(3) accepts an ASCII label of three characters and rejects four.
        // The constructor requires units even when the code has a valid length.
        // https://json-schema.org/draft/2020-12/json-schema-validation#name-maxlength
        // https://learn.microsoft.com/dotnet/standard/serialization/system-text-json/required-properties
        var result = await ParseAsync("""{"code":"A07","units":2}""");
        Assert.Equal(new ShelfCount("A07", 2), result.Value);
        Assert.True(result.IsFinal);
        var tooLong = await ParseAsync("""{"code":"A007","units":2}""");
        Assert.True(tooLong.Doomed);
        Assert.Equal("/properties/code/maxLength", tooLong.Error.KeywordLocation);
        var missing = await ParseAsync("""{"code":"A07"}""");
        Assert.True(missing.Doomed);
        Assert.Equal("/required", missing.Error.KeywordLocation);

        static async Task<Partial<ShelfCount>> ParseAsync(string json)
        {
            await foreach (var value in GeneratorExample.ReadAsync(Input(json), TestContext.Current.CancellationToken))
            {
                if (value.IsFinal)
                {
                    return value;
                }
            }
            throw new InvalidOperationException("The example returned no final snapshot.");
        }
    }

    [Fact]
    public void DialectDocsExampleMatchesCompiledSourceAndRuns()
    {
        AssertCompiledExamples(Path.Combine("docs", "dialects.md"), "DialectExample.cs");

        // Draft 2020-12 maxLength counts characters. AB3 fits within three, ABCD does not.
        // https://json-schema.org/draft/2020-12/json-schema-validation#name-maxlength
        Assert.Equal("AB3", DialectExample.ReadCode("""{"value":"AB3"}"""));
        Assert.Throws<ArgumentException>(() => DialectExample.ReadCode("""{"value":"ABCD"}"""));
    }

    [Fact]
    public async Task StreamingDocsExampleMatchesCompiledSourceAndRuns()
    {
        AssertCompiledExamples(Path.Combine("docs", "streaming.md"), "StreamingExample.cs");

        // The first delta ends inside the label. The second completes the label
        // and supplies an integer. RFC 8259 §§4, 6–7 define both token boundaries.
        // https://www.rfc-editor.org/rfc/rfc8259.txt
        var previews = new List<string>();
        StockUpdate result = await StreamingExample.ReadAsync(Input("```json\n{\"label\":\"A", "7\",\"units\":2}\n```"),
            previews.Add, TestContext.Current.CancellationToken);
        Assert.Equal<string>(["A", "A7"], previews);
        Assert.Equal(new StockUpdate("A7", 2), result);

        await Assert.ThrowsAsync<JsonException>(() => StreamingExample.ReadAsync(Input("{\"units\":\"many\"}"),
            previews.Add, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ChatDocsExampleMatchesCompiledSourceAndRuns()
    {
        AssertCompiledExamples(Path.Combine("docs", "chat.md"), "ChatExample.cs");

        // The sample requires an integer. A JSON string is a different type,
        // even when its contents look like a number (RFC 8259).
        // https://www.rfc-editor.org/rfc/rfc8259.txt
        using var client = new ScriptedChatClient("openai",
        [
            new(new ChatMessage(ChatRole.Assistant, """{"units":"7"}""")),
            new(new ChatMessage(ChatRole.Assistant, """{"units":7}""")),
        ]);
        var result = await ChatExample.ReadAsync(client, TestContext.Current.CancellationToken);
        Assert.True(result.Success);
        Assert.Equal(new StockCount(7), result.Value);
        Assert.Equal(2, result.Attempts.Count);
        Assert.Equal("/units", Assert.Single(result.Attempts[0].Errors).InstanceLocation);
    }

    private static async IAsyncEnumerable<string> Input(params string[] deltas)
    {
        await Task.Yield();
        foreach (string delta in deltas)
        {
            yield return delta;
        }
    }

    private static void AssertCompiledExamples(string document, params string[] examples)
    {
        string[] markdown = File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, document));
        int previous = -1;
        foreach (string example in examples)
        {
            string[] source = File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "Examples", example));
            int start = Array.IndexOf(markdown, "```csharp", previous + 1);
            Assert.True(start > previous);
            int end = Array.IndexOf(markdown, "```", start + 1);
            Assert.True(end > start);
            Assert.Equal(source, markdown[(start + 1)..end]);
            previous = end;
        }
        Assert.Equal(examples.Length * 2, markdown.Count(line => line.StartsWith("```", StringComparison.Ordinal)));
    }
}
