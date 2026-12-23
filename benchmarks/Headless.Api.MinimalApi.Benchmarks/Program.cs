// Copyright (c) Mahmoud Shaheen. All rights reserved.

using BenchmarkDotNet.Running;
using Headless.Api.MinimalApi.Benchmarks;

if (args is [StartupMeasurement.ChildArgument, var family])
{
    await StartupMeasurement.RunChildAsync(Enum.Parse<EndpointFamily>(family)).ConfigureAwait(false);

    return;
}

BenchmarkSwitcher.FromTypes([typeof(RequestBenchmarks)]).Run(args);
await StartupMeasurement.RunAsync(args).ConfigureAwait(false);
