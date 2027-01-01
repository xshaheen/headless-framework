// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Reflection;
using Headless.Messaging;
using Headless.Messaging.Internal;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.Extensions.DependencyInjection;

namespace Tests.Internal;

public sealed class PublishMiddlewarePipelineTests : TestBase
{
    [Fact]
    public async Task should_invoke_bus_middleware_around_inner_publish()
    {
        // given
        var recorder = new MiddlewareCallRecorder();
        var services = _CreateServices(recorder);
        services.AddScoped<IPublishMiddleware<PublishContext>, RecordingPublishMiddlewareA>();
        services.AddScoped<IPublishMiddleware<PublishContext>, RecordingPublishMiddlewareB>();
        var pipeline = _BuildPipeline(services);

        // when
        await pipeline.ExecuteAsync(
            "orders.placed",
            new MiddlewarePayload("hi"),
            MessageLane.Bus,
            options: null,
            _DirectDecision,
            innerPublish: (_, _) =>
            {
                recorder.Record("inner");
                return Task.CompletedTask;
            },
            cancellationToken: AbortToken
        );

        // then
        recorder.Calls.Should().Equal("A.before", "B.before", "inner", "B.after", "A.after");
    }

    [Fact]
    public async Task should_short_circuit_publish_when_middleware_does_not_call_next()
    {
        // given
        var recorder = new MiddlewareCallRecorder();
        var services = _CreateServices(recorder);
        services.AddScoped<IPublishMiddleware<PublishContext>, ShortCircuitPublishMiddleware>();
        var pipeline = _BuildPipeline(services);

        // when
        await pipeline.ExecuteAsync(
            "orders.placed",
            new MiddlewarePayload("hi"),
            MessageLane.Bus,
            options: null,
            _DirectDecision,
            innerPublish: (_, _) =>
            {
                recorder.Record("inner");
                return Task.CompletedTask;
            },
            cancellationToken: AbortToken
        );

        // then
        recorder.Calls.Should().Equal("short-circuit");
    }

    [Fact]
    public async Task should_log_and_suppress_post_success_publish_middleware_failure()
    {
        // given
        var recorder = new MiddlewareCallRecorder();
        var services = _CreateServices(recorder);
        services.AddScoped<IPublishMiddleware<PublishContext>, PostSuccessThrowingPublishMiddleware>();
        var pipeline = _BuildPipeline(services);

        // when
        await pipeline.ExecuteAsync(
            "orders.placed",
            new MiddlewarePayload("hi"),
            MessageLane.Bus,
            options: null,
            _DirectDecision,
            innerPublish: (_, _) =>
            {
                recorder.Record("inner");
                return Task.CompletedTask;
            },
            cancellationToken: AbortToken
        );

        // then
        recorder.Calls.Should().Equal("inner", "post-success.throw");
    }

    [Fact]
    public async Task should_rethrow_matching_oce_thrown_after_inner_publish_completed()
    {
        // given
        using var cts = new CancellationTokenSource();
        var services = _CreateServices(new MiddlewareCallRecorder());
        services.AddSingleton(cts);
        services.AddScoped<IPublishMiddleware<PublishContext>, MatchingOceAfterNextPublishMiddleware>();
        var pipeline = _BuildPipeline(services);

        // when
        var act = async () =>
            await pipeline.ExecuteAsync(
                "orders.placed",
                new MiddlewarePayload("hi"),
                MessageLane.Bus,
                options: null,
                _DirectDecision,
                innerPublish: (_, _) => Task.CompletedTask,
                cancellationToken: cts.Token
            );

        // then
        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task should_suppress_mixed_aggregate_exception_after_inner_publish_completed()
    {
        // given
        using var cts = new CancellationTokenSource();
        var services = _CreateServices(new MiddlewareCallRecorder());
        services.AddSingleton(cts);
        services.AddScoped<IPublishMiddleware<PublishContext>, MixedAggregateAfterNextPublishMiddleware>();
        var pipeline = _BuildPipeline(services);

        // when
        var act = async () =>
            await pipeline.ExecuteAsync(
                "orders.placed",
                new MiddlewarePayload("hi"),
                MessageLane.Bus,
                options: null,
                _DirectDecision,
                innerPublish: (_, _) => Task.CompletedTask,
                cancellationToken: cts.Token
            );

        // then
        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task should_not_throw_when_token_cancels_after_inner_publish_completed_and_middleware_returns_normally()
    {
        // given
        using var cts = new CancellationTokenSource();
        var recorder = new MiddlewareCallRecorder();
        var services = _CreateServices(recorder);
        services.AddSingleton(cts);
        services.AddScoped<IPublishMiddleware<PublishContext>, CancelAfterNextPublishMiddleware>();
        services.AddScoped<IPublishMiddleware<PublishContext>, RecordingPublishMiddlewareA>();
        var pipeline = _BuildPipeline(services);

        // when
        var act = async () =>
            await pipeline.ExecuteAsync(
                "orders.placed",
                new MiddlewarePayload("hi"),
                MessageLane.Bus,
                options: null,
                _DirectDecision,
                innerPublish: (_, _) =>
                {
                    recorder.Record("inner");
                    return Task.CompletedTask;
                },
                cancellationToken: cts.Token
            );

        // then
        await act.Should().NotThrowAsync();
        recorder.Calls.Should().Equal("A.before", "inner", "A.after");
    }

    [Fact]
    public async Task should_not_throw_when_inner_middleware_throws_oce_after_inner_publish_completed_and_outer_returns_normally()
    {
        // given
        using var cts = new CancellationTokenSource();
        var recorder = new MiddlewareCallRecorder();
        var services = _CreateServices(recorder);
        services.AddSingleton(cts);
        services.AddScoped<IPublishMiddleware<PublishContext>, RecordingPublishMiddlewareA>();
        services.AddScoped<IPublishMiddleware<PublishContext>, MatchingOceAfterNextPublishMiddleware>();
        var pipeline = _BuildPipeline(services);

        // when
        var act = async () =>
            await pipeline.ExecuteAsync(
                "orders.placed",
                new MiddlewarePayload("hi"),
                MessageLane.Bus,
                options: null,
                _DirectDecision,
                innerPublish: (_, _) =>
                {
                    recorder.Record("inner");
                    return Task.CompletedTask;
                },
                cancellationToken: cts.Token
            );

        // then
        await act.Should().NotThrowAsync();
        recorder.Calls.Should().Equal("A.before", "inner", "A.after");
    }

    [Fact]
    public async Task should_convert_pre_success_aggregate_with_matching_oce_to_oce()
    {
        // given
        using var cts = new CancellationTokenSource();
        var services = _CreateServices(new MiddlewareCallRecorder());
        services.AddSingleton(cts);
        services.AddScoped<IPublishMiddleware<PublishContext>, AggregateBeforeNextPublishMiddleware>();
        var pipeline = _BuildPipeline(services);

        // when
        var act = async () =>
            await pipeline.ExecuteAsync(
                "orders.placed",
                new MiddlewarePayload("hi"),
                MessageLane.Bus,
                options: null,
                _DirectDecision,
                innerPublish: (_, _) => Task.CompletedTask,
                cancellationToken: cts.Token
            );

        // then
        (await act.Should().ThrowAsync<OperationCanceledException>())
            .Which.InnerException.Should()
            .BeOfType<AggregateException>();
    }

    [Fact]
    public async Task should_rethrow_when_middleware_swallows_outer_cancellation_and_returns_normally()
    {
        // given
        using var cts = new CancellationTokenSource();
        var services = _CreateServices(new MiddlewareCallRecorder());
        services.AddSingleton(cts);
        services.AddScoped<IPublishMiddleware<PublishContext>, SwallowingOuterCancellationPublishMiddleware>();
        var pipeline = _BuildPipeline(services);

        // when
        var act = async () =>
            await pipeline.ExecuteAsync(
                "orders.placed",
                new MiddlewarePayload("hi"),
                MessageLane.Bus,
                options: null,
                _DirectDecision,
                innerPublish: (_, ct) =>
                {
                    ct.ThrowIfCancellationRequested();
                    return Task.CompletedTask;
                },
                cancellationToken: cts.Token
            );

        // then
        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task should_make_publish_context_read_only_before_middleware_resumes_after_next()
    {
        // given
        var recorder = new MiddlewareCallRecorder();
        var services = _CreateServices(recorder);
        services.AddScoped<
            IPublishMiddleware<PublishContext<MiddlewarePayload>>,
            MutatingAfterNextTypedPublishMiddleware
        >();
        var pipeline = _BuildPipeline(services);

        // when
        await pipeline.ExecuteAsync(
            "orders.placed",
            new MiddlewarePayload("hi"),
            MessageLane.Bus,
            options: null,
            _DirectDecision,
            innerPublish: (_, _) => Task.CompletedTask,
            cancellationToken: AbortToken
        );

        // then
        recorder.Calls.Should().Equal("mutation-blocked");
    }

    [Fact]
    public async Task should_make_publish_context_read_only_when_inner_middleware_short_circuits()
    {
        // given
        var recorder = new MiddlewareCallRecorder();
        var services = _CreateServices(recorder);
        services.AddScoped<IPublishMiddleware<PublishContext>, MutatingAfterNextBusPublishMiddleware>();
        services.AddScoped<IPublishMiddleware<PublishContext<MiddlewarePayload>>, ShortCircuitTypedPublishMiddleware>();
        var pipeline = _BuildPipeline(services);

        // when
        await pipeline.ExecuteAsync(
            "orders.placed",
            new MiddlewarePayload("hi"),
            MessageLane.Bus,
            options: null,
            _DirectDecision,
            innerPublish: (_, _) => Task.CompletedTask,
            cancellationToken: AbortToken
        );

        // then
        recorder.Calls.Should().Equal("typed.short-circuit", "mutation-blocked");
    }

    [Fact]
    public async Task should_keep_direct_bus_middleware_when_unmatched_typed_descriptor_exists()
    {
        // given
        var recorder = new MiddlewareCallRecorder();
        var services = _CreateServices(recorder);
        services.AddScoped<IPublishMiddleware<PublishContext>, RecordingPublishMiddlewareA>();
        new MessagingBuilder(services).AddPublishMiddlewareFor<
            MutatingAfterNextTypedPublishMiddleware,
            MiddlewarePayload
        >(MessageLane.Bus);
        var provider = services.BuildServiceProvider();
        var pipeline = new PublishMiddlewarePipeline(
            provider,
            provider.GetRequiredService<IMiddlewareDescriptorRegistry>()
        );

        // when
        await pipeline.ExecuteAsync(
            "orders.placed",
            new OtherMiddlewarePayload("hi"),
            MessageLane.Bus,
            options: null,
            _DirectDecision,
            innerPublish: (_, _) =>
            {
                recorder.Record("inner");
                return Task.CompletedTask;
            },
            cancellationToken: AbortToken
        );

        // then
        recorder.Calls.Should().Equal("A.before", "inner", "A.after");
    }

    [Fact]
    public async Task should_not_run_bus_registered_publish_middleware_on_the_queue_lane()
    {
        // given: object-typed middleware registered for the Bus lane only, and no Queue-lane middleware at all
        var recorder = new MiddlewareCallRecorder();
        var services = _CreateServices(recorder);
        new MessagingBuilder(services).AddBusPublishMiddleware<RecordingPublishMiddlewareA>();
        var provider = services.BuildServiceProvider();
        var pipeline = new PublishMiddlewarePipeline(
            provider,
            provider.GetRequiredService<IMiddlewareDescriptorRegistry>()
        );

        // when
        await pipeline.ExecuteAsync(
            "orders.placed",
            new MiddlewarePayload("hi"),
            MessageLane.Queue,
            options: null,
            _DirectQueueDecision,
            innerPublish: (_, _) =>
            {
                recorder.Record("inner");
                return Task.CompletedTask;
            },
            cancellationToken: AbortToken
        );

        // then
        recorder.Calls.Should().Equal("inner");
    }

    [Fact]
    public async Task should_run_directly_registered_publish_middleware_on_both_lanes_beside_a_registry()
    {
        // given: middleware added to DI without the builder stays lane-agnostic, even when a registry exists
        var recorder = new MiddlewareCallRecorder();
        var services = _CreateServices(recorder);
        services.AddScoped<IPublishMiddleware<PublishContext>, RecordingPublishMiddlewareA>();
        new MessagingBuilder(services).AddPublishMiddlewareFor<
            MutatingAfterNextTypedPublishMiddleware,
            MiddlewarePayload
        >(MessageLane.Bus);
        var provider = services.BuildServiceProvider();
        var pipeline = new PublishMiddlewarePipeline(
            provider,
            provider.GetRequiredService<IMiddlewareDescriptorRegistry>()
        );

        // when
        await pipeline.ExecuteAsync(
            "orders.placed",
            new OtherMiddlewarePayload("hi"),
            MessageLane.Queue,
            options: null,
            _DirectQueueDecision,
            innerPublish: (_, _) =>
            {
                recorder.Record("inner");
                return Task.CompletedTask;
            },
            cancellationToken: AbortToken
        );

        // then
        recorder.Calls.Should().Equal("A.before", "inner", "A.after");
    }

    [Fact]
    public async Task should_dispatch_concrete_subtype_through_declared_contract_middleware()
    {
        // given
        var recorder = new DeclaredContractRecorder();
        var services = new ServiceCollection();
        services.AddSingleton(recorder);
        services.AddScoped<IPublishMiddleware<PublishContext<IDeclaredContract>>, DeclaredContractMiddleware>();
        var pipeline = _BuildPipeline(services);
        var payload = new ConcreteDeclaredContract("value");

        // when
        await _ExecuteWithDeclaredContractAsync<IDeclaredContract>(pipeline, payload);

        // then
        recorder.Context.Should().NotBeNull();
        recorder.Context!.MessageType.Should().Be<IDeclaredContract>();
        _ConcreteType(recorder.Context).Should().Be<ConcreteDeclaredContract>();
        recorder.Context.Content.Should().BeSameAs(payload);
    }

    [Fact]
    public async Task should_dispatch_typed_null_through_declared_contract_middleware()
    {
        // given
        var recorder = new DeclaredContractRecorder();
        var services = new ServiceCollection();
        services.AddSingleton(recorder);
        services.AddScoped<IPublishMiddleware<PublishContext<IDeclaredContract>>, DeclaredContractMiddleware>();
        var pipeline = _BuildPipeline(services);

        // when
        await _ExecuteWithDeclaredContractAsync<IDeclaredContract>(pipeline, content: null);

        // then
        recorder.Context.Should().NotBeNull();
        recorder.Context!.MessageType.Should().Be<IDeclaredContract>();
        _ConcreteType(recorder.Context).Should().Be<IDeclaredContract>();
        recorder.Context.Content.Should().BeNull();
    }

    [Fact]
    public async Task should_build_declared_contract_context_with_given_lane_token_and_frozen_delivery_when_declared_type_differs()
    {
        // given
        var recorder = new DeclaredContractRecorder();
        var services = new ServiceCollection();
        services.AddSingleton(recorder);
        services.AddScoped<
            IPublishMiddleware<PublishContext<IDeclaredContract>>,
            DeclaredContractDelayProbeMiddleware
        >();
        var pipeline = _BuildPipeline(services);
        var payload = new ConcreteDeclaredContract("value");
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);

        // when
        await pipeline.ExecuteAsync<object>(
            "orders.placed",
            payload,
            MessageLane.Queue,
            new QueueOptions { MessageType = MessageTypeHandle.For<IDeclaredContract>() },
            _DirectQueueDecision,
            static (_, _) => Task.CompletedTask,
            cts.Token
        );

        // then
        recorder.Context.Should().NotBeNull();
        recorder.Context!.Lane.Should().Be(MessageLane.Queue);
        recorder.Context.CancellationToken.Should().Be(cts.Token);
        recorder.Context.MessageType.Should().Be<IDeclaredContract>();
        _ConcreteType(recorder.Context).Should().Be<ConcreteDeclaredContract>();
        recorder.Context.Content.Should().BeSameAs(payload);
        recorder.DelayChangeRejected.Should().BeTrue("the resolved delivery is frozen for pipeline-built contexts");
    }

    [Fact]
    public async Task should_build_independent_contexts_when_one_declared_type_is_published_twice()
    {
        // given
        var recorder = new DeclaredContractRecorder();
        var services = new ServiceCollection();
        services.AddSingleton(recorder);
        services.AddScoped<IPublishMiddleware<PublishContext<IDeclaredContract>>, DeclaredContractMiddleware>();
        var pipeline = _BuildPipeline(services);
        var first = new ConcreteDeclaredContract("first");
        var second = new OtherDeclaredContract(2);

        // when
        await _ExecuteWithDeclaredContractAsync<IDeclaredContract>(pipeline, first);
        await _ExecuteWithDeclaredContractAsync<IDeclaredContract>(pipeline, second);

        // then
        recorder.Contexts.Should().HaveCount(2);
        recorder.Contexts[0].Should().NotBeSameAs(recorder.Contexts[1]);
        recorder.Contexts[0].Content.Should().BeSameAs(first);
        _ConcreteType(recorder.Contexts[0]).Should().Be<ConcreteDeclaredContract>();
        recorder.Contexts[1].Content.Should().BeSameAs(second);
        _ConcreteType(recorder.Contexts[1]).Should().Be<OtherDeclaredContract>();
    }

    [Fact]
    public async Task should_run_each_bus_middleware_once_in_priority_order_when_several_share_a_service_type()
    {
        // given: three builder-registered middleware share IPublishMiddleware<PublishContext>, registered out of
        // priority order
        var recorder = new MiddlewareCallRecorder();
        var services = _CreateServices(recorder);
        var builder = new MessagingBuilder(services);
        builder.AddBusPublishMiddleware<RecordingPublishMiddlewareA>().WithPriority(30);
        builder.AddBusPublishMiddleware<RecordingPublishMiddlewareB>().WithPriority(10);
        builder.AddBusPublishMiddleware<RecordingPublishMiddlewareC>().WithPriority(20);
        var provider = services.BuildServiceProvider();
        var pipeline = new PublishMiddlewarePipeline(
            provider,
            provider.GetRequiredService<IMiddlewareDescriptorRegistry>()
        );

        // when
        await pipeline.ExecuteAsync(
            "orders.placed",
            new MiddlewarePayload("hi"),
            MessageLane.Bus,
            options: null,
            _DirectDecision,
            innerPublish: (_, _) =>
            {
                recorder.Record("inner");
                return Task.CompletedTask;
            },
            cancellationToken: AbortToken
        );

        // then
        recorder.Calls.Should().Equal("B.before", "C.before", "A.before", "inner", "A.after", "C.after", "B.after");
    }

    private static ServiceCollection _CreateServices(MiddlewareCallRecorder recorder)
    {
        var services = new ServiceCollection();
        services.AddSingleton(recorder);
        return services;
    }

    private static DeliveryDecision _DirectDecision =>
        DeliveryDecisionResolver.Resolve(
            MessageLane.Bus,
            DeliveryMode.Direct,
            requireCoordination: false,
            delay: null,
            DeliveryCoordination.None,
            DateTimeOffset.UnixEpoch
        );

    private static DeliveryDecision _DirectQueueDecision =>
        DeliveryDecisionResolver.Resolve(
            MessageLane.Queue,
            DeliveryMode.Direct,
            requireCoordination: false,
            delay: null,
            DeliveryCoordination.None,
            DateTimeOffset.UnixEpoch
        );

    private static IPublishMiddlewarePipeline _BuildPipeline(ServiceCollection services)
    {
        return new PublishMiddlewarePipeline(services.BuildServiceProvider());
    }

    // Declares the contract through the options, as a callback response does, so the payload's static type differs from
    // the declared one.
    private static Task _ExecuteWithDeclaredContractAsync<TDeclared>(
        IPublishMiddlewarePipeline pipeline,
        object? content
    )
        where TDeclared : class
    {
        return pipeline.ExecuteAsync(
            "orders.placed",
            content,
            MessageLane.Bus,
            new PublishOptions { MessageType = MessageTypeHandle.For<TDeclared>() },
            _DirectDecision,
            static (_, _) => Task.CompletedTask,
            AbortToken
        );
    }

    private static Type _ConcreteType(PublishContext context)
    {
        var property = typeof(PublishContext).GetProperty(
            nameof(PublishContext.ConcreteMessageType),
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly
        );
        property.Should().NotBeNull("callback middleware requires the concrete response type separately");
        return (Type)property!.GetValue(context)!;
    }
}

internal sealed record MiddlewarePayload(string Value);

internal sealed record OtherMiddlewarePayload(string Value);

internal interface IDeclaredContract;

internal sealed record ConcreteDeclaredContract(string Value) : IDeclaredContract;

internal sealed record OtherDeclaredContract(int Value) : IDeclaredContract;

internal sealed class DeclaredContractRecorder
{
    public PublishContext<IDeclaredContract>? Context { get; set; }

    public List<PublishContext<IDeclaredContract>> Contexts { get; } = [];

    public bool DelayChangeRejected { get; set; }
}

internal sealed class DeclaredContractMiddleware(DeclaredContractRecorder recorder)
    : IPublishMiddleware<PublishContext<IDeclaredContract>>
{
    public ValueTask InvokeAsync(
        PublishContext<IDeclaredContract> context,
        PublishNext next,
        CancellationToken cancellationToken
    )
    {
        recorder.Context = context;
        recorder.Contexts.Add(context);
        return next(cancellationToken);
    }
}

internal sealed class DeclaredContractDelayProbeMiddleware(DeclaredContractRecorder recorder)
    : IPublishMiddleware<PublishContext<IDeclaredContract>>
{
    public ValueTask InvokeAsync(
        PublishContext<IDeclaredContract> context,
        PublishNext next,
        CancellationToken cancellationToken
    )
    {
        recorder.Context = context;

        try
        {
            context.WithDelayTime(TimeSpan.FromMinutes(5));
        }
        catch (InvalidOperationException)
        {
            recorder.DelayChangeRejected = true;
        }

        return next(cancellationToken);
    }
}

internal sealed class MiddlewareCallRecorder
{
    private readonly System.Collections.Concurrent.ConcurrentQueue<string> _calls = new();

    public IReadOnlyList<string> Calls => _calls.ToArray();

    public void Record(string call)
    {
        _calls.Enqueue(call);
    }
}

internal sealed class RecordingPublishMiddlewareA(MiddlewareCallRecorder recorder) : IPublishMiddleware<PublishContext>
{
    public async ValueTask InvokeAsync(PublishContext context, PublishNext next, CancellationToken cancellationToken)
    {
        recorder.Record("A.before");
        await next(cancellationToken);
        recorder.Record("A.after");
    }
}

internal sealed class RecordingPublishMiddlewareB(MiddlewareCallRecorder recorder) : IPublishMiddleware<PublishContext>
{
    public async ValueTask InvokeAsync(PublishContext context, PublishNext next, CancellationToken cancellationToken)
    {
        recorder.Record("B.before");
        await next(cancellationToken);
        recorder.Record("B.after");
    }
}

internal sealed class RecordingPublishMiddlewareC(MiddlewareCallRecorder recorder) : IPublishMiddleware<PublishContext>
{
    public async ValueTask InvokeAsync(PublishContext context, PublishNext next, CancellationToken cancellationToken)
    {
        recorder.Record("C.before");
        await next(cancellationToken);
        recorder.Record("C.after");
    }
}

internal sealed class ShortCircuitPublishMiddleware(MiddlewareCallRecorder recorder)
    : IPublishMiddleware<PublishContext>
{
    public ValueTask InvokeAsync(PublishContext context, PublishNext next, CancellationToken cancellationToken)
    {
        recorder.Record("short-circuit");
        return ValueTask.CompletedTask;
    }
}

internal sealed class PostSuccessThrowingPublishMiddleware(MiddlewareCallRecorder recorder)
    : IPublishMiddleware<PublishContext>
{
    public async ValueTask InvokeAsync(PublishContext context, PublishNext next, CancellationToken cancellationToken)
    {
        await next(cancellationToken);
        recorder.Record("post-success.throw");
        throw new ObjectDisposedException(nameof(PostSuccessThrowingPublishMiddleware));
    }
}

internal sealed class MatchingOceAfterNextPublishMiddleware(CancellationTokenSource source)
    : IPublishMiddleware<PublishContext>
{
    public async ValueTask InvokeAsync(PublishContext context, PublishNext next, CancellationToken cancellationToken)
    {
        await next(cancellationToken);
        await source.CancelAsync();
        throw new OperationCanceledException(source.Token);
    }
}

internal sealed class MixedAggregateAfterNextPublishMiddleware(CancellationTokenSource source)
    : IPublishMiddleware<PublishContext>
{
    public async ValueTask InvokeAsync(PublishContext context, PublishNext next, CancellationToken cancellationToken)
    {
        await next(cancellationToken);
        await source.CancelAsync();
        throw new AggregateException(
            new InvalidOperationException("diagnostic sibling"),
            new OperationCanceledException(source.Token)
        );
    }
}

internal sealed class CancelAfterNextPublishMiddleware(CancellationTokenSource source)
    : IPublishMiddleware<PublishContext>
{
    public async ValueTask InvokeAsync(PublishContext context, PublishNext next, CancellationToken cancellationToken)
    {
        await next(cancellationToken);
        await source.CancelAsync();
    }
}

internal sealed class AggregateBeforeNextPublishMiddleware(CancellationTokenSource source)
    : IPublishMiddleware<PublishContext>
{
    public async ValueTask InvokeAsync(PublishContext context, PublishNext next, CancellationToken cancellationToken)
    {
        await source.CancelAsync();
        throw new AggregateException(
            new InvalidOperationException("diagnostic sibling"),
            new OperationCanceledException(source.Token)
        );
    }
}

internal sealed class SwallowingOuterCancellationPublishMiddleware(CancellationTokenSource source)
    : IPublishMiddleware<PublishContext>
{
    public async ValueTask InvokeAsync(PublishContext context, PublishNext next, CancellationToken cancellationToken)
    {
        await source.CancelAsync();

        try
        {
            await next(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            // The pipeline must re-check its token after this normal return.
        }
    }
}

internal sealed class MutatingAfterNextTypedPublishMiddleware(MiddlewareCallRecorder recorder)
    : IPublishMiddleware<PublishContext<MiddlewarePayload>>
{
    public async ValueTask InvokeAsync(
        PublishContext<MiddlewarePayload> context,
        PublishNext next,
        CancellationToken cancellationToken
    )
    {
        await next(cancellationToken);

        try
        {
            context.Options = new PublishOptions { TenantId = "too-late" };
        }
        catch (InvalidOperationException)
        {
            recorder.Record("mutation-blocked");
        }
    }
}

internal sealed class MutatingAfterNextBusPublishMiddleware(MiddlewareCallRecorder recorder)
    : IPublishMiddleware<PublishContext>
{
    public async ValueTask InvokeAsync(PublishContext context, PublishNext next, CancellationToken cancellationToken)
    {
        await next(cancellationToken);

        try
        {
            context.WithOptions(new PublishOptions { TenantId = "too-late" });
        }
        catch (InvalidOperationException)
        {
            recorder.Record("mutation-blocked");
        }
    }
}

internal sealed class ShortCircuitTypedPublishMiddleware(MiddlewareCallRecorder recorder)
    : IPublishMiddleware<PublishContext<MiddlewarePayload>>
{
    public ValueTask InvokeAsync(
        PublishContext<MiddlewarePayload> context,
        PublishNext next,
        CancellationToken cancellationToken
    )
    {
        recorder.Record("typed.short-circuit");
        return ValueTask.CompletedTask;
    }
}
