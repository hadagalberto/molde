using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Jobs;
using BenchmarkDotNet.Running;
using BenchmarkDotNet.Toolchains.InProcess.NoEmit;
using Molde.Benchmarks;

if (Environment.GetEnvironmentVariable("MOLDE_RUN_BENCHMARKS") != "1")
{
    Console.WriteLine("Set MOLDE_RUN_BENCHMARKS=1 to run the benchmarks.");
    return 0;
}

var config = DefaultConfig.Instance
    .WithArtifactsPath(Path.Combine("artifacts", "benchmarks"))
    .AddJob(Job.ShortRun.DontEnforcePowerPlan()
        .WithToolchain(new InProcessNoEmitToolchain(TimeSpan.FromMinutes(2), logOutput: false)));
var summary = BenchmarkRunner.Run<StructuredOutputBenchmarks>(config);
return summary.Reports.All(report => report.Success) ? 0 : 1;
