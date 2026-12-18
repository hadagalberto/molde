# Changelog

## [Unreleased]

## [0.1.0] — 2026-12-18

First release on NuGet: `Molde`, `Molde.Extensions.AI`, `Molde.Generator` (compile-time analyzer package) and `Molde.Cli` (the `molde` .NET tool, `dotnet tool install --global Molde.Cli`).

### Publishing

- Add the `release.yml` workflow. For each `v*` tag that equals `VersionPrefix`, it builds, checks formatting, runs the tests with the coverage gate, then packs and checks the four packages. It publishes them with NuGet Trusted Publishing (GitHub OIDC, no stored API key) from the `nuget` environment, which accepts only `v*` tags. A 409 from nuget.org passes only if the version really exists there, so a reserved ID is not reported as "already exists".
- Set the package version to 0.1.0 and add the MIT license, authors, project URL, repository and tags to the package metadata.
- The READMEs show NuGet badges and install commands. SPEC, AGENTS and CONTRIBUTING now describe publishing through the release workflow.

### Robustness and contributor documentation

- Report invalid commands and dialects, and identify input files and CLR types in CLI errors. Schema export reports invalid numeric range bounds and expected converter configuration errors with exit code 1.
- Make the README and documentation examples self-contained, clarify CLI and provider behavior, and add setup, build, format and test instructions for contributors.
- Extend coverage for CLI diagnostics, declared root references, Gemini constant validation, annotated character contracts and malformed Unicode in tool arguments. Fix the seeds for property tests.

### Correctness and security pass

- Count object member checks and unsuccessful property-pattern attempts toward validation work limits. Bound provider snapshot expansion and CLI lint input. Escape control characters in CLI diagnostics.
- Reject malformed Unicode in direct tool arguments before invocation. Observe cancellation before delivering previews or final values after deserialization.
- Align runtime and generated `char` schemas with System.Text.Json and report unsupported derived converter attributes during generation.

### Independent audit (2026-12)

- Reject malformed Unicode in schemas, responses and CLI input files. Return the documented CLI exit code for an invalid CLR type name.
- Bound validation work across shared references and deduplicate shared streaming rules. Use structural hashing for `uniqueItems` while preserving exact decimal and object equality.
- Enforce non-null roots for opaque reference contracts, run DataAnnotations on converter-backed CLR values, and generate the System.Text.Json `TimeSpan` string shape.
- Add manual CI dispatch and NuGet caching across the existing platform matrix. See the [audit](docs/AUDIT-CODEX-2026-12.md).

### Review fixes (2026-12)

- Fixed provider dialect compilation of `[JsonPolymorphic]` types. The discriminator's `required` list beside the union is now distributed into each branch instead of failing for every provider dialect.
- OpenAI and Anthropic compilation now rejects an object whose dropped `allOf`, `if`/`then`/`else`, `dependentSchemas` or `dependentRequired` names undeclared properties. Previously the closed provider object made every valid document fail post-validation while the transform log reported `PostValidation`.
- Dialect selection now recognizes the OpenTelemetry provider names reported through `ChatClientMetadata.ProviderName` (`gcp.gemini`, `gcp.gen_ai`, `gcp.vertex_ai`, `azure.ai.openai`). Such clients previously fell back to the Generic dialect.
- **Behavior change:** the exported root of a reference type is now non-null, in both the runtime exporter and the generator. OpenAI no longer wraps every CLR class in a `value` envelope, and a `null` response for a class no longer counts as a successful typed result. `Nullable<T>` roots keep null.
- The tests now vendor all 46 draft 2020-12 JSON-Schema-Test-Suite files and assert that unsupported features fail loudly. They also compare the validator and the stream parser with JsonSchema.Net on generated schemas, and measure tokenizer linearity by allocation. See [the review](docs/REVIEW-2026-12.md).

### Milestone 5

- Added the incremental `[MoldeSchema]` generator with embedded JSON Schema, XML descriptions, and typed streaming backed by source-generated System.Text.Json metadata.
- Added a Linux Native AOT smoke test, compile-and-run examples in both READMEs, per-assembly line coverage, and opt-in BenchmarkDotNet measurements.
- Added a manually dispatched dry-run pack workflow and packaged the generator as a compiler analyzer.
- Reject malformed DataAnnotations regular expressions before wrapping them as JSON Schema patterns.
- Fixed Native AOT build errors in the schema generator and enabled trim and AOT diagnostics in regular generator builds.

### Earlier milestones

- Added draft 2020-12 export and validation, provider dialect compilation with transform logs, and the schema CLI.
- Added incremental typed JSON streaming, Microsoft.Extensions.AI typed chat and tools, provider SDK wire tests, and bounded repair attempts.
