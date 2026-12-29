// Copyright (c) Mahmoud Shaheen. All rights reserved.

using BenchmarkDotNet.Running;
using Headless.Mediator.Benchmarks;

BenchmarkSwitcher.FromTypes([typeof(SendBenchmarks)]).Run(args, BenchmarkRunConfig.Create(args));
