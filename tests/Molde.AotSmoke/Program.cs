using System.Text.Json;
using Molde;
using Molde.Examples;

if (JsonSerializer.IsReflectionEnabledByDefault)
{
    return 1;
}

// OpenAI requires an object root. The requested record root is a non-null object.
// https://developers.openai.com/api/docs/guides/structured-outputs#supported-schemas
CompiledSchema schema = ShelfCount.MoldeContract.Compile(SchemaDialect.OpenAIStrict);
if (schema.Validate("""{"code":"A07","units":7}""").Count != 0 ||
    schema.Validate("""{"code":"A07","units":"7"}""").Count == 0 ||
    schema.Validate("null").Count == 0)
{
    return 2;
}

bool preview = false;
bool final = false;
await foreach (Partial<ShelfCount> part in GeneratorExample.ReadAsync(Input("{\"code\":\"A", "07\",\"units\":7}")))
{
    preview |= !part.IsFinal && part.Value?.Code == "A";
    final |= part.IsFinal && !part.Doomed && part.Value is { Code: "A07", Units: 7 };
}
if (!preview || !final)
{
    return 3;
}

// The profile rejects ambiguous objects with duplicate names.
// https://www.rfc-editor.org/rfc/rfc8259#section-4
await foreach (Partial<ShelfCount> part in GeneratorExample.ReadAsync(Input("""{"code":"A07","code":"B07","units":7}""")))
{
    if (part.IsFinal)
    {
        return part.Doomed ? 0 : 4;
    }
}
return 5;

static async IAsyncEnumerable<string> Input(params string[] deltas)
{
    await Task.Yield();
    foreach (string delta in deltas)
    {
        yield return delta;
    }
}
