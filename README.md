# Molde

[![NuGet Molde](https://img.shields.io/nuget/v/Molde.svg?label=Molde)](https://www.nuget.org/packages/Molde)
[![NuGet Molde.Extensions.AI](https://img.shields.io/nuget/v/Molde.Extensions.AI.svg?label=Molde.Extensions.AI)](https://www.nuget.org/packages/Molde.Extensions.AI)
[![NuGet Molde.Generator](https://img.shields.io/nuget/v/Molde.Generator.svg?label=Molde.Generator)](https://www.nuget.org/packages/Molde.Generator)
[![NuGet Molde.Cli](https://img.shields.io/nuget/v/Molde.Cli.svg?label=Molde.Cli)](https://www.nuget.org/packages/Molde.Cli)

Molde exports JSON Schema draft 2020-12 from .NET 10 serialization contracts and validates JSON before deserialization. It uses the schema metadata that System.Text.Json exposes for naming, required members and converters. For structured output, it can compile that schema for OpenAI, Anthropic, Gemini, or Ollama and validate constraints the provider cannot express. [Provider dialects](docs/dialects.md)

## Install

The packages are on NuGet and target .NET 10:

- [`Molde`](https://www.nuget.org/packages/Molde): schema export, validation, provider dialects and streaming. Run `dotnet add package Molde`.
- [`Molde.Extensions.AI`](https://www.nuget.org/packages/Molde.Extensions.AI): typed chat responses and tool schemas for Microsoft.Extensions.AI. Run `dotnet add package Molde.Extensions.AI`.
- [`Molde.Generator`](https://www.nuget.org/packages/Molde.Generator): compile-time schemas and Native AOT readers, used with `Molde`. Run `dotnet add package Molde.Generator`.
- [`Molde.Cli`](https://www.nuget.org/packages/Molde.Cli): the `molde` command as a .NET tool. Run `dotnet tool install --global Molde.Cli`.

### Build from source

To try changes that are not published yet, clone the repository and run `dotnet pack -c Release -o artifacts/packages`. Then add the local folder as a package source, for example `dotnet add package Molde --version 0.1.0 --source artifacts/packages`. The [contributor guide](CONTRIBUTING.md) lists the build and test commands.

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
        var options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            RespectRequiredConstructorParameters = true,
        };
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

## Generate a schema and reader for Native AOT

Add `Molde.Generator` alongside `Molde` and provide a System.Text.Json source-generated context. The generated `MoldeContract` exposes the schema and streaming reader. [Generator reference](docs/generator.md)

```csharp
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using System.Threading;
using Molde;

namespace Molde.Examples;

[MoldeSchema(typeof(ShelfJsonContext))]
public partial record ShelfCount([property: StringLength(3)] string Code, int Units);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(ShelfCount))]
internal sealed partial class ShelfJsonContext : JsonSerializerContext;

public static class GeneratorExample
{
    public static IAsyncEnumerable<Partial<ShelfCount>> ReadAsync(IAsyncEnumerable<string> deltas,
        CancellationToken cancellationToken = default) =>
        ShelfCount.MoldeContract.CreateStream().ReadAsync(deltas, cancellationToken);
}
```

See [known limitations](docs/limitations.md), [benchmarks](docs/benchmarks.md), the [changelog](CHANGELOG.md), and the [contributor guide](CONTRIBUTING.md).

## License

MIT. See [LICENSE](LICENSE). The release workflow (`.github/workflows/release.yml`) publishes the four packages to NuGet when a `v*` tag is pushed.
