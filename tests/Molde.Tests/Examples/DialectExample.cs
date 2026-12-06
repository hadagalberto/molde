using System;
using System.Text.Json;
using Molde;

namespace Molde.Examples;

public static class DialectExample
{
    public static string ReadCode(string response)
    {
        var compiled = SchemaCompiler.Compile(
            """{"type":"string","maxLength":3}""",
            SchemaDialect.OpenAIStrict);

        // Send compiled.Schema as the strict response schema.
        var errors = compiled.Validate(response, out JsonElement payload);
        return errors.Count == 0
            ? payload.GetString()!
            : throw new ArgumentException(errors[0].Message, nameof(response));
    }
}
