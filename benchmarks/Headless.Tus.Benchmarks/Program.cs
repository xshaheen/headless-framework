// Copyright (c) Mahmoud Shaheen. All rights reserved.

using BenchmarkDotNet.Running;
using Headless.Tus.Benchmarks;

if (args is ["requests"])
{
    await StorageRequestScenario.RunAsync();

    return;
}

await BenchmarkSwitcher.FromTypes([typeof(TusS3UploadBenchmarks)]).RunAsync(args, BenchmarkRunConfig.Create(args));
