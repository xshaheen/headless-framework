// Copyright (c) Mahmoud Shaheen. All rights reserved.

using BenchmarkDotNet.Running;
using Headless.Testing.Benchmarks;

BenchmarkSwitcher.FromTypes([typeof(DatabaseResetBenchmarks)]).Run(args, BenchmarkRunConfig.Create(args));
