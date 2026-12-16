# Benchmarks

From the repository root, set the opt-in environment variable with `$env:MOLDE_RUN_BENCHMARKS = '1'` in PowerShell or `export MOLDE_RUN_BENCHMARKS=1` in a POSIX shell. Run `dotnet run --project benchmarks/Molde.Benchmarks -c Release`. The benchmark project uses BenchmarkDotNet 0.15.8 for timing and allocation measurements. The in-process toolchain uses a two-minute timeout per benchmark. Reports are written under `artifacts/benchmarks`. [BenchmarkDotNet package](https://www.nuget.org/packages/BenchmarkDotNet/0.15.8)

## Sample run

Measured on 2026-12-04 using .NET 10.0.14, Windows 11 x64, and an AMD Ryzen 9 7900X3D. The payload has 128 synthetic stock rows and occupies 9,345 UTF-8 bytes. Streaming reads slices of 1,024 characters and materializes typed previews. Throughput divides the input size in decimal megabytes by the mean operation time.

| Operation | Mean | Allocated per operation | Input MB/s |
| --- | ---: | ---: | ---: |
| Export JSON Schema from the source-generated contract | 10.04 µs | 4.91 KiB | — |
| Validate with a parsed schema | 579.95 µs | 299.47 KiB | 16.1 |
| Deserialize the full payload with System.Text.Json | 67.41 µs | 42.63 KiB | 138.6 |
| Read deltas, validate, and deserialize previews and final value | 1,450.92 µs | 987.08 KiB | 6.4 |

These measurements describe this workload and machine. Payload shape, delta size, and the number of snapshots affect streaming costs.
