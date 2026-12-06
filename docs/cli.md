# Schema CLI

The internal .NET tool package `Molde.Cli` exposes the `molde` command. The solution also builds `src/molde-cli`, which can run through `dotnet run --project src/molde-cli --` with the same arguments.

Set `assembly` to the path of a built .NET assembly, `type` to its case-sensitive full CLR type name, and `schema` to the path of a draft 2020-12 JSON Schema file.

```sh
molde schema "$assembly" "$type" --dialect openai-strict --explain
molde lint "$schema" --dialect gemini
```

`schema` exports the type with default System.Text.Json settings and prints the provider schema to standard output. With `--explain` it writes the transform log as JSON to standard error. A missing `before` or `after` field indicates an absent value. JSON null is shown explicitly. Keep runtime dependencies alongside the assembly. Use trusted assemblies because the schema command loads application code to resolve the type and its serialization metadata.

`lint` reads a source schema in Molde's [draft 2020-12 subset](validation.md). It reports each transformation the requested dialect needs, including metadata changes, with its JSON Pointer and semantic impact on standard error. It also reports compiler rejections.

Schema files may use UTF-8, or UTF-16 and UTF-32 with a byte-order mark. `lint` returns exit code 1 for malformed text encoding or more than 16,777,216 decoded UTF-16 code units. Plain-text diagnostics escape control characters in input-derived text.

The dialect names are `generic`, `openai-strict`, `anthropic`, `anthropic-tool`, `gemini`, `gemini-response-schema` and `ollama`. `--help` prints the commands and dialect names.

| Exit code | Meaning |
| --- | --- |
| 0 | Schema printed, help printed, or lint found no required transformations. |
| 1 | Schema could not compile, lint found required transformations, or the source was invalid. |
| 2 | Invalid command, arguments, or dialect name. |
| 3 | Input file or assembly could not be loaded, or the CLR type was missing. |
