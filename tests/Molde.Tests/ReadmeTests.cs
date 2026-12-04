using System.Text.Json;
using Microsoft.Extensions.AI;
using Molde.Examples;

namespace Molde.Tests;

public sealed class ReadmeTests
{
    [Theory]
    [InlineData("README.md")]
    [InlineData("README.pt-BR.md")]
    public void ReadmeExampleMatchesCompiledSourceAndRuns(string readme)
    {
        AssertCompiledExample(readme, "StockExample.cs");

        // The example record requires a string code and an integer Units parameter.
        // https://learn.microsoft.com/dotnet/standard/serialization/system-text-json/extract-schema
        Assert.Empty(StockExample.Validate("""{"code":"A7","units":2}"""));
        Assert.NotEmpty(StockExample.Validate("""{"Code":"A7","units":2}"""));
        ValidationError error = Assert.Single(StockExample.Validate("""{"code":"A7","units":"2"}"""));
        Assert.Equal("/units", error.InstanceLocation);
        Assert.Equal("/properties/units/type", error.KeywordLocation);
    }

    [Fact]
    public void DialectDocsExampleMatchesCompiledSourceAndRuns()
    {
        AssertCompiledExample(Path.Combine("docs", "dialects.md"), "DialectExample.cs");

        // Draft 2020-12 maxLength counts characters. AB3 fits within three, ABCD does not.
        // https://json-schema.org/draft/2020-12/json-schema-validation#name-maxlength
        Assert.Equal("AB3", DialectExample.ReadCode("""{"value":"AB3"}"""));
        Assert.Throws<ArgumentException>(() => DialectExample.ReadCode("""{"value":"ABCD"}"""));
    }

    [Fact]
    public async Task StreamingDocsExampleMatchesCompiledSourceAndRuns()
    {
        AssertCompiledExample(Path.Combine("docs", "streaming.md"), "StreamingExample.cs");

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

        static async IAsyncEnumerable<string> Input(params string[] deltas)
        {
            await Task.Yield();
            foreach (string delta in deltas)
            {
                yield return delta;
            }
        }
    }

    [Fact]
    public async Task ChatDocsExampleMatchesCompiledSourceAndRuns()
    {
        AssertCompiledExample(Path.Combine("docs", "chat.md"), "ChatExample.cs");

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

    private static void AssertCompiledExample(string document, string example)
    {
        string[] markdown = File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, document));
        string[] source = File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "Examples", example));
        int start = Array.IndexOf(markdown, "```csharp");
        Assert.True(start >= 0);
        int end = Array.IndexOf(markdown, "```", start + 1);
        Assert.True(end > start);
        Assert.Equal(source, markdown[(start + 1)..end]);
        Assert.Equal(2, markdown.Count(line => line.StartsWith("```", StringComparison.Ordinal)));
    }
}
