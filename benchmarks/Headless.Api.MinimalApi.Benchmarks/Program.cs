// Copyright (c) Mahmoud Shaheen. All rights reserved.

using BenchmarkDotNet.Running;
using Headless.Api.MinimalApi.Benchmarks;

if (args is [StartupMeasurement.ChildArgument, var family])
{
    await StartupMeasurement.RunChildAsync(Enum.Parse<EndpointFamily>(family)).ConfigureAwait(false);

    return;
}

await BenchmarkSwitcher.FromTypes([typeof(RequestBenchmarks)]).RunAsync(args).ConfigureAwait(false);
await StartupMeasurement.RunAsync(args).ConfigureAwait(false);
