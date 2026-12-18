# Source generator

Reference `Molde` and add `Molde.Generator` as a compile-time package: `dotnet add package Molde` and `dotnet add package Molde.Generator`. The generator package is a development dependency, so it is not passed on to consumers of your package. The analyzer runs in the .NET 10 SDK compiler host. Mark a top-level, non-generic partial class, struct or record with `[MoldeSchema(typeof(YourJsonContext))]`. Register the model with `[JsonSerializable]` and use the default or metadata generation mode. The System.Text.Json generator supplies deserialization metadata. [System.Text.Json source generation](https://learn.microsoft.com/dotnet/standard/serialization/system-text-json/source-generation)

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

The generated `ShelfCount.MoldeContract.SchemaJson` is a draft 2020-12 JSON string constant. `Compile(dialect)` applies the same provider rules as [the runtime compiler](dialects.md). `CreateStream(options)` creates a [stream reader](streaming.md) for the generic payload. Validate and decode provider envelopes before passing their payloads to this reader. The reader uses metadata from the context's generated `Default` instance and reuses the parsed schema across streams.

## Compile-time contract

- The generator understands public properties, included fields, `JsonPropertyName`, `JsonIgnore`, required properties and constructor parameters, built-in naming policies, nullable values, arrays, common generic collections, string-keyed dictionaries, and recursive model types. Polymorphic abstract classes can declare concrete subclasses with distinct string or integer discriminators. The root is non-null, matching the runtime exporter. Nullable members keep their null alternative.
- Integer enums use an integer schema. String enums use their declared names, including `JsonStringEnumMemberName`, and allow the serializer's integer fallback.
- A built-in `char` is a string containing one non-surrogate UTF-16 code unit. An explicit `RegularExpression` combines with that constraint.
- `TimeSpan` uses a pattern for the serializer's canonical constant format, such as `-1.02:03:04.5000000`. The pattern checks the shape. Deserialization checks the component ranges. [System.Text.Json TimeSpan converter](https://github.com/dotnet/runtime/blob/v10.0.0/src/libraries/System.Text.Json/src/System/Text/Json/Serialization/Converters/Value/TimeSpanConverter.cs)
- XML `summary` text and `Description` populate descriptions. `Description` takes precedence on the same symbol. Standard length, range, regex, email and URL annotations use the [generic validation mappings](validation.md). The generator parses string range bounds as invariant numbers.
- `MOLDE001` identifies unsupported contracts. For custom converters, polymorphic fallback, unsupported collection types or serializer settings, use `SchemaExporter.Export(JsonTypeInfo)` with the desired context. See [known limitations](limitations.md).

## AOT verification

The Linux CI job builds and runs the same sample as Native AOT. The executable disables reflection-based JSON serialization and checks an OpenAI wire schema, partial and final deserialization, and duplicate-name rejection. Provider compilation happens at runtime against the embedded schema, so the caller can select a provider without rebuilding. [Native AOT deployment](https://learn.microsoft.com/dotnet/core/deploying/native-aot/)

The generator pins `Microsoft.CodeAnalysis.CSharp` 4.14.0 for the incremental compiler API. Roslyn is supplied by the SDK host at build time. The package contains the analyzer in `analyzers/dotnet/cs`. [Roslyn package](https://www.nuget.org/packages/Microsoft.CodeAnalysis.CSharp/4.14.0)
