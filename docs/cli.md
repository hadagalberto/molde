# Schema CLI

The .NET tool package [`Molde.Cli`](https://www.nuget.org/packages/Molde.Cli) exposes the `molde` command. Install it with `dotnet tool install --global Molde.Cli`. From the repository root, you can run without installing the tool by substituting `dotnet run --project src/molde-cli --` for `molde` in the examples.

Set `assembly` to the path of a built .NET assembly, `type` to its case-sensitive full CLR type name, and `schema` to the path of a draft 2020-12 JSON Schema file.

```sh
molde schema "$assembly" "$type" --dialect openai-strict --explain
molde lint "$schema" --dialect gemini
```

`schema` exports the type with default System.Text.Json settings and prints the provider schema to standard output. With `--explain` it writes the transform log as JSON to standard error on success. A missing `before` or `after` field indicates an absent value. JSON null is shown explicitly. Use the assembly from its build output so its dependency manifest and runtime dependencies are available. Use trusted assemblies because the schema command loads application code to resolve the type and its serialization metadata.

`lint` reads a source schema in Molde's [draft 2020-12 subset](validation.md). It reports each transformation the requested dialect needs, including metadata changes, with its JSON Pointer and semantic impact on standard error. It also reports compiler rejections.

Schema files may use UTF-8, or UTF-16 and UTF-32 with a byte-order mark. `lint` returns exit code 1 for malformed text encoding or more than 16,777,216 decoded UTF-16 code units. Plain-text diagnostics escape control characters in input-derived text.

The case-insensitive dialect names are `generic`, `openai-strict`, `anthropic`, `anthropic-tool`, `gemini`, `gemini-response-schema` and `ollama`. Use `--help`, `schema --help` or `lint --help` to see the commands and dialect names. Usage errors give the reason before showing the command syntax. File and type errors identify the input on standard error.

If a CLR range bound cannot be converted to its declared numeric type, `schema` reports the property and bound. For expected serializer configuration errors raised by a converter constructor, it reports the underlying cause. Both failures return exit code 1.

| Exit code | Meaning |
| --- | --- |
| 0 | Schema printed, help printed, or lint found no required transformations. |
| 1 | The CLR serialization contract or source schema was invalid or unsupported, or lint found required transformations. |
| 2 | Invalid command, arguments, or dialect name. |
| 3 | Input file or assembly could not be loaded, or the CLR type was missing. |
