using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Molde;

internal static class SchemaPattern
{
    internal const string CharPattern = @"^[\u0000-\uD7FF\uE000-\uFFFF](?![\s\S])";
    private static readonly TimeSpan MatchTimeout = TimeSpan.FromMilliseconds(100);

    public static Regex Compile(string pattern) =>
        new(pattern, RegexOptions.CultureInvariant | RegexOptions.ECMAScript, MatchTimeout);

    private static string FromRegularExpression(string pattern)
    {
        // Check the input on its own so it cannot borrow syntax from the wrapper.
        _ = new Regex(pattern, RegexOptions.CultureInvariant, MatchTimeout);

        // RegularExpressionAttribute allows an empty string and otherwise
        // matches the entire value. JSON Schema patterns search for a substring.
        string wrapped = $"^(?:{pattern})?(?![\\s\\S])";
        _ = Compile(wrapped);
        return wrapped;
    }

    public static void ApplyRegularExpression(JsonObject schema, string pattern)
    {
        string wrapped = FromRegularExpression(pattern);
        if (schema["pattern"] is { } existing)
        {
            wrapped = $"(?={existing.GetValue<string>()}){wrapped}";
        }
        schema["pattern"] = wrapped;
    }
}
