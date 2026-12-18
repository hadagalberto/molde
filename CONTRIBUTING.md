# Contributing to Molde

Install the .NET 10 SDK and open a terminal at the repository root. `global.json` sets the minimum SDK to 10.0.100 and permits newer stable .NET 10 feature bands. Use `dotnet --version` to check which SDK the repository selects. `dotnet restore` restores the solution's pinned NuGet dependencies. The test suite uses local fixtures, fake chat clients and loopback HTTP servers with synthetic data. It needs no provider account, credentials or separately installed service.

## Build and verify

- Run `dotnet build -warnaserror -c Release` to compile the solution, type-check the code and run the build analyzers.
- Run `dotnet format --verify-no-changes --no-restore` to check formatting. To apply formatting locally, use `dotnet format --no-restore` and review the diff.
- Run `dotnet test -c Release --no-build --timeout 5m --minimum-expected-tests 1` to run the full suite through Microsoft.Testing.Platform. To run one class, append `--filter-class Molde.Tests.CliTests`.
- Run `dotnet test -c Release --no-build --timeout 5m --minimum-expected-tests 1 --coverlet --coverlet-threshold 90 --coverlet-threshold-type line --coverlet-threshold-stat minimum --coverlet-include '[Molde*]*'` to reproduce the CI coverage gate. Each instrumented Molde assembly must reach 90% line coverage.

CI runs these checks on Linux, Windows and macOS. It also builds and executes a [Linux Native AOT smoke test](docs/generator.md#aot-verification). [Benchmarks](docs/benchmarks.md) run separately and require explicit opt-in.

## Project layout

| Path | Contents |
| --- | --- |
| `src/Molde` | Schema export, validation, provider compilation and streaming |
| `src/Molde.Extensions.AI` | Typed chat responses, repair and tool parameter schemas |
| `src/Molde.Generator` | Roslyn incremental schema and stream generator |
| `src/molde-cli` | Schema export and lint commands |
| `tests/Molde.Tests` | Tests, vendored schema fixtures and compiled documentation examples |
| `tests/Molde.AotSmoke` | Native AOT smoke program using the documented generator example |
| `benchmarks/Molde.Benchmarks` | Opt-in BenchmarkDotNet project |
| `docs` | User guides and reference documentation |
| `tools` | Script for refreshing the pinned JSON Schema test fixtures |

Use [SPEC.md](SPEC.md) for scope and design. Add regression tests with an independent source for expected results. Update the matching files in `tests/Molde.Tests/Examples` when editing a C# snippet, and update the executable CLI tests when changing [CLI examples](docs/cli.md). Record user-visible changes under [Unreleased](CHANGELOG.md#unreleased).

## Releases

Packages are published to NuGet only by the [release workflow](.github/workflows/release.yml) when a `v*` tag is pushed. The tag must equal `v` plus `VersionPrefix` from `Directory.Build.props`, and `CHANGELOG.md` must have a dated section for that version. Do not publish packages manually.

By contributing, you agree that your contribution is licensed under the [MIT License](LICENSE).
