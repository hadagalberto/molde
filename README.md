# Molde

Molde exports JSON Schema draft 2020-12 from .NET 10 serialization contracts and validates JSON before deserialization. It uses the same naming, required member and converter settings as System.Text.Json. For structured output, it can compile that schema for OpenAI, Anthropic, Gemini, or Ollama and validate constraints the provider cannot express. [Provider dialects](docs/dialects.md)

## Generate a schema and validate JSON

The example accepts an object with a string `code` and an integer `units`. An empty result means the document satisfies the schema. Each error identifies the instance value and the schema assertion with JSON Pointers.

```csharp
using System.Collections.Generic;
using System.Text.Json;
using Molde;

namespace Molde.Examples;

public static class StockExample
{
    public static IReadOnlyList<ValidationError> Validate(string json)
    {
        var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
        var schema = SchemaExporter.Export(typeof(Stock), options);
        var validator = SchemaValidator.Parse(schema.ToJsonString());
        return validator.Validate(json);
    }

    private sealed record Stock(string Code, int Units);
}
```

See [validation and known limitations](docs/validation.md) for the supported keywords, DataAnnotations mappings, and test fixture sources. A [Portuguese README](README.pt-BR.md) is also available.

Use [`MoldeStream<T>`](docs/streaming.md) to read typed previews from text deltas, track completed JSON paths, and detect when a response can no longer satisfy its schema.

Use [Molde.Extensions.AI](docs/chat.md) for typed chat responses, streaming previews, bounded repairs, and function parameter schemas. The [`molde` CLI](docs/cli.md) exports schemas, explains provider transformations, and checks JSON Schema files.
