// Copyright (c) Mahmoud Shaheen. All rights reserved.

using BenchmarkDotNet.Attributes;
using Headless.Messaging.Benchmarks.Support;
using Headless.Messaging.Internal;
using Microsoft.Extensions.DependencyInjection;

namespace Headless.Messaging.Benchmarks.Scenarios;

/// <summary>
/// Measures the per-message consume dispatch path (<see cref="ConsumeMiddlewarePipeline.ExecuteAsync"/>).
/// Each call exercises the residual hot-path costs on this path:
/// <list type="bullet">
/// <item>F-2 — middleware resolution (<c>_ResolveMiddleware</c>): GetServices + LINQ/array materialization per call.</item>
/// <item>F-14 — header copy: <c>new MessageHeader(originHeaders)</c> clones the header dictionary per call.</item>
/// </list>
/// Vary <see cref="MiddlewareCount"/> to characterize the F-2 component.
/// </summary>
[MemoryDiagnoser]
public class ConsumeDispatchBenchmarks
{
    // The dispatch the Messaging source generator emitted for NoOpBenchmarkConsumer, read from the generated module the
    // way a host's catalog receives it, so the measured path runs the same dispatch a real delivery does.
    private static readonly MessageConsumerDispatch _GeneratedDispatch = _ReadGeneratedDispatch<MessagingModule>();

    private ServiceProvider _provider = null!;
    private ConsumeMiddlewarePipeline _pipeline = null!;
    private ConsumerContext _context = null!;
    private BenchmarkPayload _payload = null!;

    [Params(0, 1, 5)]
    public int MiddlewareCount { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        var services = new ServiceCollection();
        for (var i = 0; i < MiddlewareCount; i++)
        {
            services.AddScoped<IConsumeMiddleware<ConsumeContext>, NoOpConsumeMiddleware>();
        }

        _provider = services.BuildServiceProvider();
        _pipeline = new ConsumeMiddlewarePipeline(_provider, EmptyRuntimeConsumerRegistry.Instance);
        _payload = new BenchmarkPayload("payload");
        _context = _BuildConsumerContext(_payload);

        // Warm up: the first dispatch resolves and caches the consumer's middleware chain and JITs the generic
        // dispatch path. Run one dispatch in setup so that one-time cost is excluded from the measured path.
        _pipeline
            .ExecuteAsync(_BuildConsumerContext(_payload), _payload, CancellationToken.None)
            .GetAwaiter()
            .GetResult();
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        _provider.Dispose();
    }

    [Benchmark]
    public Task ExecuteDispatch()
    {
        return _pipeline.ExecuteAsync(_context, _payload, CancellationToken.None);
    }

    private static MessageConsumerDispatch _ReadGeneratedDispatch<TModule>()
        where TModule : IMessagingModule
    {
        var catalog = new MessagingCatalogBuilder();
        catalog.AddModule(typeof(TModule), TModule.Register);

        return catalog.Consumers.Single().Dispatch
            ?? throw new InvalidOperationException($"{typeof(TModule).Name} declares no single-message consumer.");
    }

    private static ConsumerContext _BuildConsumerContext(BenchmarkPayload payload)
    {
        var descriptor = new ConsumerExecutorDescriptor
        {
            ConsumerType = typeof(NoOpBenchmarkConsumer),
            MessageType = typeof(BenchmarkPayload),
            MessageBinding = ConsumeMessageBinding.For<BenchmarkPayload>(),
            Lane = MessageLane.Bus,
            MessageName = "benchmark.payload",
            SubscriptionName = NoOpBenchmarkConsumer.Identity,
            ConsumerIdentity = NoOpBenchmarkConsumer.Identity,
            Dispatch = _GeneratedDispatch,
        };

        var origin = new Message(
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                [Headers.MessageId] = "msg-1",
                [Headers.MessageName] = "benchmark.payload",
                [Headers.Type] = nameof(BenchmarkPayload),
                [Headers.Intent] = nameof(MessageLane.Bus),
                [Headers.CorrelationId] = "correlation-1",
                [Headers.CorrelationSequence] = "0",
                [Headers.SentTime] = "2026-01-01T00:00:00.0000000+00:00",
                [Headers.TenantId] = "tenant-1",
                [Headers.ConsumerIdentity] = NoOpBenchmarkConsumer.Identity,
                [Headers.ExecutionInstanceId] = "host-1",
            },
            payload
        );

        return new ConsumerContext(
            descriptor,
            new MediumMessage
            {
                StorageId = Guid.NewGuid(),
                Origin = origin,
                Content = "{}",
                Lane = MessageLane.Bus,
                Added = DateTimeOffset.UtcNow,
            }
        );
    }
}
