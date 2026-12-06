# Generic JSON Schema validation

`SchemaExporter.Export` accepts a CLR type with optional `JsonSerializerOptions` or an existing `JsonTypeInfo`. Use the metadata overload with a System.Text.Json source-generated context in trimmed or Native AOT applications. The exporter preserves the serialization contract and adds a draft 2020-12 declaration. The root of a reference type is non-null because a request for `T` asks for a `T`. `Nullable<T>` roots keep null. Recursive and reused exporter references resolve through `$defs/root`, and a referenced root is copied to the top level without its null alternative so nested nullable uses keep it. [System.Text.Json schema exporter](https://learn.microsoft.com/dotnet/standard/serialization/system-text-json/extract-schema)

`SchemaValidator.Parse` checks the schema before evaluating an instance, including keywords in unused definitions and conditional branches. Unsupported keywords, dialects and reference forms throw `NotSupportedException`. Malformed schemas produce `ArgumentException` for invalid keyword values and `JsonException` for invalid JSON. Malformed instance JSON throws `JsonException`. Both inputs reject duplicate decoded property names and unpaired surrogates, including within unused values. A parsed validator can be reused across documents. [RFC 8259](https://www.rfc-editor.org/rfc/rfc8259#section-8.2)

`Validate` returns a list of failed assertions. `InstanceLocation` points to the instance value. A missing required member is reported at its containing object. `KeywordLocation` points to the assertion in the schema, including the resolved target for an error reached through a reference. A failed `anyOf`, `oneOf`, `not` or `contains` assertion reports its keyword location. The empty pointer refers to the document root. [RFC 6901](https://www.rfc-editor.org/rfc/rfc6901.html)

## Supported keywords

| Kind | Keywords |
| --- | --- |
| Declarations and references | `$schema`, `$defs`, `$ref` with document-local JSON Pointer fragments |
| All values | Boolean schemas, `type`, `const`, `enum` |
| Numbers | `minimum`, `maximum`, `exclusiveMinimum`, `exclusiveMaximum`, `multipleOf` |
| Strings | `minLength`, `maxLength`, `pattern` |
| Arrays | `prefixItems`, `items`, `contains`, `minContains`, `maxContains`, `minItems`, `maxItems`, `uniqueItems` |
| Objects | `properties`, `patternProperties`, `additionalProperties`, `propertyNames`, `required`, `dependentRequired`, `dependentSchemas`, `minProperties`, `maxProperties` |
| Logic | `allOf`, `anyOf`, `oneOf`, `not`, `if`, `then`, `else` |
| Metadata | `$comment`, `title`, `description`, `default`, `examples`, `readOnly`, `writeOnly`, `deprecated`, `format`, `contentEncoding`, `contentMediaType` |

Numeric assertions use exact decimal arithmetic. String lengths count Unicode code points. Metadata does not affect the validity of an instance. [Draft 2020-12 core](https://json-schema.org/draft/2020-12/json-schema-core), [Draft 2020-12 validation](https://json-schema.org/draft/2020-12/json-schema-validation)

## Annotation mappings

| .NET attribute | Exported keyword |
| --- | --- |
| `Description` | `description` |
| `Range` with finite `sbyte`, `byte`, `short`, `ushort`, `int`, `uint`, `long`, `ulong`, `float`, `double` or `decimal` operands | `minimum` and `maximum`, or the exclusive variants. Numeric conversion errors identify the invalid bound. |
| `StringLength`, `MinLength`, `MaxLength` on strings | `minLength` and `maxLength` |
| `MinLength`, `MaxLength` on collections or dictionaries | `minItems` and `maxItems`, or `minProperties` and `maxProperties` |
| `RegularExpression` | `pattern`, wrapped to match the whole string and allow empty strings |
| `EmailAddress`, `Url` | `format: email`, `format: uri` |

## Known limitations

- The validator supports one schema resource per document. It rejects external references, anchors, `$id`, dynamic references, `contentSchema` and the `unevaluated*` keywords. Pointer targets must be in supported schema positions.
- Pattern evaluation uses .NET's ECMAScript regex mode, whose syntax and Unicode behavior differ from a JavaScript engine. A match that exceeds the regex timeout throws `InvalidOperationException`. Evaluation also throws on a same-instance reference cycle, more than 256 active object schemas, or more than 100,000 combined schema applications, object member scans, dependency checks and property-pattern attempts. Parsing uses System.Text.Json's default depth limit of 64. `uniqueItems` uses structural hashes and checks equality on collisions, preserving decimal equality and ignoring object member order. Hash collisions and the size of nested values still affect the cost. Callers set input and memory budgets.
- The exported schema inherits the .NET 10 exporter's approximations, including nullability for collection elements, converter-defined representations, dictionary key types and numeric fallback for string enums. Custom converters can yield permissive schemas. Use the serializer for the full CLR conversion contract. [System.Text.Json schema exporter](https://learn.microsoft.com/dotnet/standard/serialization/system-text-json/extract-schema)
- DataAnnotations are translated when the serializer metadata exposes them. Schema length constraints count code points, while .NET string attributes count UTF-16 code units. Range constraints apply to JSON numbers. Regular expression translations are limited to patterns with compatible regex semantics. `format` is annotation-only, including `email`, `uri`, `date-time` and `uuid`. Generic validation errors identify JSON locations. The [chat integration](chat.md) provides typed post-deserialization checks, CLR member paths and repair.

## Test oracles and dependencies

The test suite vendors all 46 files of the upstream draft 2020-12 JSON-Schema-Test-Suite directory at the pinned revision. Groups inside the supported subset must produce the expected result for every instance. Groups that need an unsupported feature, such as `$id`, anchors, dynamic or remote references, `contentSchema`, a custom metaschema or the `unevaluated*` keywords, explicitly assert that schema loading rejects them. `tools/fetch-schema-suite.mjs` fetches the pinned source files and their MIT license with Node.js. Normal test runs use the local fixtures. [Upstream revision](https://github.com/json-schema-org/JSON-Schema-Test-Suite/tree/d69537acea93fd7481ad80ff3015d88ab0b13d5a/tests/draft2020-12), [Vendored license](../tests/Molde.Tests/Fixtures/Draft202012/LICENSE)

The exporter tests use hand-written positive and negative documents and FsCheck-generated recursive documents. Each document is evaluated independently with JsonSchema.Net. xUnit v3 runs through Microsoft.Testing.Platform on .NET 10. `coverlet.MTP` 10.1.1 integrates the line coverage gate with that runner. [Coverlet MTP package](https://www.nuget.org/packages/coverlet.MTP/10.1.1)
