// Copyright (c) Mahmoud Shaheen. All rights reserved.

using BenchmarkDotNet.Running;
using Headless.Jobs.Benchmarks;

if (args.Contains("--scheduler-latency-probe", StringComparer.Ordinal))
{
    await JobsTaskSchedulerBenchmarks.RunLatencyProbeAsync().ConfigureAwait(false);
    return;
}

if (args.Contains("--worker-pool-probe", StringComparer.Ordinal))
{
    await JobsWorkerPoolProbe.RunAsync().ConfigureAwait(false);
    return;
}

await BenchmarkSwitcher
    .FromTypes([
        typeof(JobRunBenchmarks),
        typeof(JobsRequestSerializationBenchmarks),
        typeof(JobsExecutionFanoutBenchmarks),
        typeof(JobsTaskSchedulerBenchmarks),
        typeof(CronNextOccurrenceBenchmarks),
        typeof(CronEvaluationFingerprintBenchmarks),
    ])
    .RunAsync(args, BenchmarkRunConfig.Create(args))
    .ConfigureAwait(false);
