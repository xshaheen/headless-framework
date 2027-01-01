// Copyright (c) Mahmoud Shaheen. All rights reserved.

using BenchmarkDotNet.Attributes;
using Headless.Primitives;

namespace Headless.Mediator.Benchmarks;

/// <summary>
/// The cost of one send through <c>ISender</c>, from a scope that already resolved the handler, with a handler that
/// completes synchronously and returns a cached value. What is left is what dispatch itself costs.
/// </summary>
/// <remarks>
/// This class names no mediator type, so its rows stay comparable when the mediator is replaced: only
/// <see cref="MediatorWorkload"/> changes.
/// </remarks>
[MemoryDiagnoser]
public class SendBenchmarks
{
    private MediatorWorkload _workload = null!;

    /// <summary>How many pass-through behaviors wrap the handler.</summary>
    [Params(0, 1, 3)]
    public int Behaviors { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        _workload = MediatorWorkload.Create(Behaviors);
    }

    [GlobalCleanup]
    public ValueTask CleanupAsync()
    {
        return _workload.DisposeAsync();
    }

    [Benchmark]
    public ValueTask<Result<OrderView>> ReferenceResponse()
    {
        return _workload.SendForReferenceAsync();
    }

    [Benchmark]
    public ValueTask<Result<int>> StructResponse()
    {
        return _workload.SendForStructAsync();
    }

    [Benchmark]
    public ValueTask<Result> NoValue()
    {
        return _workload.SendWithoutValueAsync();
    }
}

/// <summary>The reference-type response.</summary>
public sealed record OrderView(int Id);
