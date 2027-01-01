// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using BenchmarkDotNet.Attributes;
using Headless.Primitives;
using Headless.Reliability;
using Microsoft.Extensions.DependencyInjection;

namespace Headless.Jobs.Benchmarks;

/// <summary>
/// What one job run costs around the handler: the execute middleware chain, and the generated invoker that builds the
/// job from the run's scope. The job and the middleware do nothing, so every allocated byte is the framework's.
/// </summary>
public class JobRunBenchmarks
{
    private readonly JobContext _jobContext = new() { FunctionName = NoOpBenchmarkJob.Identity };
    private readonly JobExecuteNext _handler = static _ => ValueTask.FromResult(Result.Success);
    private ServiceProvider _services = null!;
    private JobFunctionDelegate _invoker = null!;
    private JobExecuteContext _context = null!;
    private JobMiddlewarePipeline _none = null!;
    private JobMiddlewarePipeline _one = null!;
    private JobMiddlewarePipeline _three = null!;

    [GlobalSetup]
    public void Setup()
    {
        _services = new ServiceCollection()
            .AddSingleton<BenchmarkClock>()
            .AddSingleton<BenchmarkLedger>()
            .BuildServiceProvider();

        // The invoker the module source generator emitted, read from the generated module the way a host's catalog does.
        var catalog = new JobsCatalogBuilder();
        catalog.AddModule(typeof(BenchmarkModule), _Register<BenchmarkModule>);
        var registry = catalog.Build([], [], configuration: null);
        _invoker = registry.Functions[NoOpBenchmarkJob.Identity].Delegate;

        _context = new JobExecuteContext(
            registry.Descriptors[NoOpBenchmarkJob.Identity],
            new JobExecutionState { FunctionName = NoOpBenchmarkJob.Identity },
            _jobContext,
            attempt: 0,
            _services
        );
        _none = _Pipeline(0);
        _one = _Pipeline(1);
        _three = _Pipeline(3);
    }

    [GlobalCleanup]
    public void Cleanup() => _services.Dispose();

    [Benchmark(Description = "Generated invoker")]
    public Task<Result> Invoke() => _invoker(_services, _jobContext, CancellationToken.None);

    [Benchmark(Description = "Middleware chain, none")]
    public ValueTask<Result> DispatchNone() => _none.DispatchExecuteAsync(_context, _handler, CancellationToken.None);

    [Benchmark(Description = "Middleware chain, one")]
    public ValueTask<Result> DispatchOne() => _one.DispatchExecuteAsync(_context, _handler, CancellationToken.None);

    [Benchmark(Description = "Middleware chain, three")]
    public ValueTask<Result> DispatchThree() => _three.DispatchExecuteAsync(_context, _handler, CancellationToken.None);

    private static void _Register<TModule>(JobsCatalogBuilder catalog)
        where TModule : IJobsModule => TModule.Register(catalog);

    private static JobMiddlewarePipeline _Pipeline(int count) =>
        JobMiddlewarePipeline.Create(
            [],
            Enumerable
                .Range(0, count)
                .Select(static i => new JobExecuteMiddlewareRegistration(
                    string.Create(CultureInfo.InvariantCulture, $"middleware-{i}"),
                    Function: null,
                    Priority: i,
                    static (_, next, token) => next(token)
                ))
        );
}

public sealed class BenchmarkClock;

public sealed class BenchmarkLedger;

/// <summary>A job with the usual shape: one constructor that takes its services.</summary>
[Job(Identity, FailurePolicy = typeof(NoRetryFailurePolicy))]
public sealed class NoOpBenchmarkJob(BenchmarkClock clock, BenchmarkLedger ledger) : IJob
{
    public const string Identity = "benchmarks.no-op";

    public BenchmarkClock Clock { get; } = clock;

    public BenchmarkLedger Ledger { get; } = ledger;

    public ValueTask<Result> ExecuteAsync(JobContext context, CancellationToken cancellationToken) =>
        ValueTask.FromResult(Result.Success);
}
