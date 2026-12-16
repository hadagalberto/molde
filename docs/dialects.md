# Provider dialects

Use `SchemaExporter.ExportForDialect` with a CLR type or `JsonTypeInfo`. Use `SchemaCompiler.Compile` if you already have a draft 2020-12 schema in Molde's [validation subset](validation.md). Both APIs return a `CompiledSchema`. Put its `Schema` in the request field for the chosen provider, then call `Validate` on the JSON response. On success, the overload with an `out` parameter returns the original payload shape for deserialization.

## Provider profiles

Sources checked 2026-12-04. The table describes the syntax Molde emits.

| Dialect | Request field | Retained or rewritten features |
| --- | --- | --- |
| `Generic` | Draft 2020-12 schema | Preserves the input and validates it with the generic validator. [Supported subset](validation.md), [Draft 2020-12 validation](https://json-schema.org/draft/2020-12/json-schema-validation) |
| `OpenAIStrict` | Strict `text.format.schema` or `response_format.json_schema.schema` | Closed objects with all keys required, nullable optional properties, local `$defs` and `$ref`, recursive objects and arrays, `anyOf`, scalar enums and constants, documented formats, simple patterns, numeric bounds and multiples, and item counts. [OpenAI Structured Outputs](https://developers.openai.com/api/docs/guides/structured-outputs#supported-schemas) |
| `Anthropic` | `output_config.format.schema` | Closed objects, optional keys, local acyclic references, scalar enums and constants, defaults, `anyOf`, compatible standalone `allOf`, documented formats, simple patterns, and `minItems` of 0 or 1. [Claude Structured Outputs](https://platform.claude.com/docs/en/build-with-claude/structured-outputs#json-schema-limitations) |
| `AnthropicTool` | Tool `input_schema` with `strict: true` | Same profile as `Anthropic` with an object root. A nullable object root is narrowed to object so a CLR class can supply tool inputs. [Claude strict tool use](https://platform.claude.com/docs/en/agents-and-tools/tool-use/strict-tool-use) |
| `Gemini` | `generationConfig.responseJsonSchema` with JSON MIME type | JSON Schema types, unions, string and numeric enums, local references, tuple prefixes, inclusive numeric bounds, item counts and boolean or schema-valued `additionalProperties`. A representable constant becomes a single-value enum unless the schema already declares an enum. In that case Molde checks the constant locally. [Gemini structured outputs](https://aistudio.google.com/docs/structured-output#json-schema-support), [Gemini API discovery](https://generativelanguage.googleapis.com/$discovery/rest?version=v1beta) |
| `GeminiResponseSchema` | `generationConfig.responseSchema` with JSON MIME type | OpenAPI type names, `nullable: true` for a single type paired with null, string enums, defaults, `anyOf`, simple patterns, inclusive numeric bounds, item counts as REST integer strings, and inlined acyclic references. [Gemini REST Schema object](https://aistudio.google.com/api-reference/generate-content#Resource:Schema), [OpenAPI 3.0.3](https://spec.openapis.org/oas/v3.0.3#schema-object) |
| `Ollama` | Local API `format` | JSON Schema types, properties, required keys, scalar enums and constants, `anyOf`, additional properties, bounded item and string counts, integer bounds, simple anchored patterns, and inlined acyclic references. [Ollama Structured Outputs](https://docs.ollama.com/capabilities/structured-outputs), [llama.cpp grammar conversion](https://github.com/ggml-org/llama.cpp/blob/master/grammars/README.md#json-schemas--gbnf) |

## Compilation and validation

1. Molde loads the source with the draft 2020-12 subset validator. Unknown keywords, duplicate members, and references outside the document are rejected.
2. Molde applies the selected keyword profile to schema nodes, including array elements, union branches and definitions. `oneOf` becomes `anyOf` on the wire, with exclusivity checked against the original schema. A `required` list beside a union, as System.Text.Json emits for a `[JsonPolymorphic]` discriminator, is copied into each object branch (`distribute-required`). Draft 2020-12 applies both keywords to the same instance, so the copy accepts the same values. A branch that is a kept `$ref`, or an object branch that does not declare a required name, is rejected. Reference targets can move into root `$defs` or be inlined. At a reference site, sibling assertions that the provider profile cannot combine with the target are retained for post-validation. An unsupported shape produces an exception with the dialect and JSON Pointer.
3. OpenAI and Anthropic close every declared object. Typed dictionaries and schema-defined arbitrary key patterns are rejected for these dialects. So is an object whose dropped in-place keywords (`allOf`, `if`, `then`, `else`, `dependentSchemas` or `dependentRequired`) name a property that the object does not declare, because the closed provider object could never contain it. This check looks at property names only and does not prove that the remaining schema is satisfiable. OpenAI requires every declared property and adds a null alternative where an optional property originally rejected null. OpenAI uses a required `value` field around a root that cannot be sent directly as an object, including a nullable object or root union.
4. Molde checks the resulting schema against the documented limits it can measure. OpenAI allows 5,000 properties, 10 nested object or array levels, 1,000 enum entries and 120,000 characters across property names, definition names, and string enum and const values. An enum with more than 250 entries is limited to 15,000 characters across its string values. Characters are counted as Unicode scalars. Nesting is measured after rewriting, follows local references, and stops on recursive re-entry into a schema. Each compiled Anthropic schema is limited to 24 optional and 16 union-typed parameters. Shared schemas count at their use sites. [OpenAI schema limits](https://developers.openai.com/api/docs/guides/structured-outputs#supported-schemas), [Claude complexity limits](https://platform.claude.com/docs/en/build-with-claude/structured-outputs#schema-complexity-limits)
5. For OpenAI and Anthropic, `Validate` first checks the provider JSON Schema. OpenAI then removes a null sentinel only where compilation added it and unwraps the root envelope when present. All dialects validate the resulting payload against the full original schema. For example, a Gemini response can satisfy the emitted string schema while failing the original `maxLength`. Source errors use JSON Pointers in the decoded payload and original schema. Errors from the OpenAI or Anthropic wire schema use pointers in the supplied response and emitted schema.

Each `SchemaTransform` reports a source JSON Pointer in `Path`, a rule name, and immutable JSON values in `Before` and `After`. An absent value differs from a JSON null. `SemanticImpact` describes the effect of the change.

| Impact | Meaning |
| --- | --- |
| `None` | Schema assertions are preserved, for example when changing syntax or removing an annotation. |
| `PostValidation` | The original assertion remains active in `Validate`, for example an Anthropic numeric bound or a Gemini string length. |
| `ProviderRestriction` | The provider schema is narrower, for example when closing an object. |
| `WireShape` | The shape changes for the provider, for example with an OpenAI envelope or optional null sentinel. |

```csharp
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
```

## Known limitations

- The profiles are tested locally against documented schemas. Live acceptance varies by model, endpoint and grammar implementation. OpenAI fine-tuned models support fewer keywords than the OpenAI profile. Gemini and Ollama's backend grammar budgets and Anthropic's internal compilation limits cannot be predicted locally. Anthropic's request-wide aggregation, including its 20-tool limit, belongs to the request builder.
- Molde keeps a conservative subset of patterns, format names, intersections and structural unions. Standalone boolean schemas and unconstrained branches may need explicit types. `format` remains annotation-only in local validation. CLR object validation with DataAnnotations and CLR member-path mapping belong to the typed validation stage.
- Gemini JSON cycles must cross a non-required property and their server-side expansion can be truncated. Anthropic, Gemini OpenAPI and Ollama reject recursive references in this profile. Molde applies additional local compilation limits on schema expansion and reference traversal, including references inside assertions it drops for closed objects. Provider compilation also caps the combined length of serialized snapshots at 16,777,216 UTF-16 code units, including transform log snapshots. Callers set their own input and memory budgets.
- In overlapping OpenAI unions, the first matching wire branch determines sentinel handling. Prefer a discriminator with distinct values when branches need different interpretations of null. Provider-added restrictions can exclude values that satisfied the original schema, including arbitrary keys in an OpenAI or Anthropic object.
- Gemini OpenAPI and Ollama responses are checked against the original JSON Schema. Provider-specific annotations and grammar details such as key order are outside local validation. The Ollama grammar can treat omitted `additionalProperties` as closed. Molde retains Ollama counts and integer bounds within its conservative 32-bit profile. Ollama Cloud does not currently support structured outputs. [Ollama Structured Outputs](https://docs.ollama.com/capabilities/structured-outputs), [llama.cpp grammar conversion](https://github.com/ggml-org/llama.cpp/blob/master/grammars/README.md#json-schemas--gbnf)
