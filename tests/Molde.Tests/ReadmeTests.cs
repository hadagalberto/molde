using Molde.Examples;

namespace Molde.Tests;

public sealed class ReadmeTests
{
    [Theory]
    [InlineData("README.md")]
    [InlineData("README.pt-BR.md")]
    public void ReadmeExampleMatchesCompiledSourceAndRuns(string readme)
    {
        string[] markdown = File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, readme));
        string[] source = File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "Examples", "StockExample.cs"));
        int start = Array.IndexOf(markdown, "```csharp");
        Assert.True(start >= 0);
        int end = Array.IndexOf(markdown, "```", start + 1);
        Assert.True(end > start);
        Assert.Equal(source, markdown[(start + 1)..end]);
        Assert.Equal(2, markdown.Count(line => line.StartsWith("```", StringComparison.Ordinal)));

        // The example record requires a string code and an integer Units parameter.
        // https://learn.microsoft.com/dotnet/standard/serialization/system-text-json/extract-schema
        Assert.Empty(StockExample.Validate("""{"code":"A7","units":2}"""));
        Assert.NotEmpty(StockExample.Validate("""{"Code":"A7","units":2}"""));
        ValidationError error = Assert.Single(StockExample.Validate("""{"code":"A7","units":"2"}"""));
        Assert.Equal("/units", error.InstanceLocation);
        Assert.Equal("/properties/units/type", error.KeywordLocation);
    }
}
