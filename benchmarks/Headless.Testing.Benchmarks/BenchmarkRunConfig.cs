// Copyright (c) Mahmoud Shaheen. All rights reserved.

using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Engines;
using BenchmarkDotNet.Jobs;

namespace Headless.Testing.Benchmarks;

internal static class BenchmarkRunConfig
{
    public static IConfig Create(string[] args)
    {
        var config = ManualConfig
            .Create(DefaultConfig.Instance)
            .WithArtifactsPath(Path.Combine("artifacts", "benchmark", "Testing"));

        // Every operation needs its own dirty tables, written by the iteration setup, so one iteration is one reset.
        if (!args.Any(arg => arg is "-j" or "--job" || arg.StartsWith("--job=", StringComparison.Ordinal)))
        {
            config.AddJob(
                Job.Default.WithId("reset")
                    .WithStrategy(RunStrategy.Monitoring)
                    .WithInvocationCount(1)
                    .WithUnrollFactor(1)
                    .WithWarmupCount(5)
                    .WithIterationCount(40)
            );
        }

        return config;
    }
}
