// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using BenchmarkDotNet.Running;
using Headless.Messaging.Benchmarks;
using Headless.Messaging.Benchmarks.Scenarios;

if (args is ["relay"])
{
    await PostgreSqlRelayScenario.RunAsync();

    return;
}

if (args is ["outbox-save"])
{
    await OutboxSaveScenario.RunAsync();

    return;
}

if (args is ["send-window"])
{
    await ParallelSendWindowScenario.RunAsync();

    return;
}

if (args is ["storage-lifecycle", .. var options])
{
    await StorageLifecycleScenario.RunAsync(
        TimeSpan.FromSeconds(options.Length > 0 ? int.Parse(options[0], CultureInfo.InvariantCulture) : 3),
        rounds: options.Length > 1 ? int.Parse(options[1], CultureInfo.InvariantCulture) : 3,
        relaxed: options.Length > 2 && string.Equals(options[2], "relaxed", StringComparison.Ordinal)
    );

    return;
}

await BenchmarkSwitcher
    .FromTypes([
        typeof(ConsumeDispatchBenchmarks),
        typeof(PublishDispatchBenchmarks),
        typeof(MessageHeaderBenchmarks),
        typeof(DelayedSchedulingBenchmarks),
        typeof(RetryEngineBenchmarks),
        typeof(ContentRefreshBenchmarks),
        typeof(TransportSendMetadataBenchmarks),
    ])
    .RunAsync(args, BenchmarkRunConfig.Create());
