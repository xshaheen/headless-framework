// Copyright (c) Mahmoud Shaheen. All rights reserved.

using BenchmarkDotNet.Running;
using Headless.Management.Benchmarks;

await BenchmarkSwitcher
    .FromTypes([typeof(PermissionCheckBenchmarks), typeof(SettingReadBenchmarks), typeof(FeatureReadBenchmarks)])
    .RunAsync(args, BenchmarkRunConfig.Create(args))
    .ConfigureAwait(false);
