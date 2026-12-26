// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging;
using Headless.Messaging.Internal;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;

namespace Tests.Internal;

public sealed class ConsumeMiddlewarePipelineTests : TestBase
{
    [Fact]
    public async Task should_reject_unsupported_lane_header_before_dispatch_without_requiring_a_logger()
    {
        // given
        var recorder = new MiddlewareCallRecorder();
        var pipeline = _BuildPipeline(_CreateServices(recorder));
        var context = _BuildConsumerContext();
        context.MediumMessage.Origin.Headers[Headers.Intent] = "Unknown";

        // when
        var act = () => pipeline.ExecuteAsync(context, new MiddlewarePayload("hi"), AbortToken);

        // then
        await act.Should().ThrowExactlyAsync<InvalidOperationException>().WithMessage("*'Unknown'*");
        recorder.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task should_refuse_a_descriptor_without_a_message_binding_before_dispatch()
    {
        // given
        var recorder = new MiddlewareCallRecorder();
        var pipeline = _BuildPipeline(_CreateServices(recorder));
        var context = _BuildConsumerContext(withBinding: false);

        // when
        var act = () => pipeline.ExecuteAsync(context, new MiddlewarePayload("hi"), AbortToken);

        // then
        await act.Should().ThrowExactlyAsync<InvalidOperationException>().WithMessage("*declares no message type*");
        recorder.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task should_keep_registration_lane_authoritative_when_compatible_header_disagrees()
    {
        // given
        var recorder = new MiddlewareCallRecorder();
        var pipeline = _BuildPipeline(_CreateServices(recorder));
        var context = _BuildConsumerContext();
        context.MediumMessage.Origin.Headers[Headers.Intent] = "Queue";

        // when
        await pipeline.ExecuteAsync(context, new MiddlewarePayload("hi"), AbortToken);

        // then
        recorder.Calls.Should().Equal("dispatcher");
    }

    [Fact]
    public async Task should_invoke_bus_middleware_around_dispatcher()
    {
        // given
        var recorder = new MiddlewareCallRecorder();
        var services = _CreateServices(recorder);
        services.AddScoped<IConsumeMiddleware<ConsumeContext>, RecordingConsumeMiddlewareA>();
        services.AddScoped<IConsumeMiddleware<ConsumeContext>, RecordingConsumeMiddlewareB>();
        var pipeline = _BuildPipeline(services);

        // when
        await pipeline.ExecuteAsync(_BuildConsumerContext(), new MiddlewarePayload("hi"), AbortToken);

        // then
        recorder.Calls.Should().Equal("A.before", "B.before", "dispatcher", "B.after", "A.after");
    }

    [Fact]
    public async Task should_log_and_suppress_post_success_consume_middleware_failure()
    {
        // given
        var recorder = new MiddlewareCallRecorder();
        var services = _CreateServices(recorder);
        services.AddScoped<IConsumeMiddleware<ConsumeContext>, PostSuccessThrowingConsumeMiddleware>();
        var pipeline = _BuildPipeline(services);

        // when
        await pipeline.ExecuteAsync(_BuildConsumerContext(), new MiddlewarePayload("hi"), AbortToken);

        // then
        recorder.Calls.Should().Equal("dispatcher", "post-success.throw");
    }

    [Fact]
    public async Task should_rethrow_matching_oce_thrown_after_consumer_completed()
    {
        // given
        using var cts = new CancellationTokenSource();
        var services = _CreateServices(new MiddlewareCallRecorder());
        services.AddSingleton(cts);
        services.AddScoped<IConsumeMiddleware<ConsumeContext>, MatchingOceAfterNextConsumeMiddleware>();
        var pipeline = _BuildPipeline(services);

        // when
        var act = async () =>
            await pipeline.ExecuteAsync(_BuildConsumerContext(), new MiddlewarePayload("hi"), cts.Token);

        // then
        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task should_not_throw_when_token_cancels_after_consumer_completed_and_middleware_returns_normally()
    {
        // given
        using var cts = new CancellationTokenSource();
        var recorder = new MiddlewareCallRecorder();
        var services = _CreateServices(recorder);
        services.AddSingleton(cts);
        services.AddScoped<IConsumeMiddleware<ConsumeContext>, CancelAfterNextConsumeMiddleware>();
        services.AddScoped<IConsumeMiddleware<ConsumeContext>, RecordingConsumeMiddlewareA>();
        var pipeline = _BuildPipeline(services);

        // when
        var act = async () =>
            await pipeline.ExecuteAsync(_BuildConsumerContext(), new MiddlewarePayload("hi"), cts.Token);

        // then
        await act.Should().NotThrowAsync();
        recorder.Calls.Should().Equal("A.before", "dispatcher", "A.after");
    }

    [Fact]
    public async Task should_not_throw_when_inner_middleware_throws_oce_after_consumer_completed_and_outer_returns_normally()
    {
        // given
        using var cts = new CancellationTokenSource();
        var recorder = new MiddlewareCallRecorder();
        var services = _CreateServices(recorder);
        services.AddSingleton(cts);
        services.AddScoped<IConsumeMiddleware<ConsumeContext>, RecordingConsumeMiddlewareA>();
        services.AddScoped<IConsumeMiddleware<ConsumeContext>, MatchingOceAfterNextConsumeMiddleware>();
        var pipeline = _BuildPipeline(services);

        // when
        var act = async () =>
            await pipeline.ExecuteAsync(_BuildConsumerContext(), new MiddlewarePayload("hi"), cts.Token);

        // then
        await act.Should().NotThrowAsync();
        recorder.Calls.Should().Equal("A.before", "dispatcher", "A.after");
    }

    [Fact]
    public async Task should_convert_pre_success_aggregate_with_matching_oce_to_oce()
    {
        // given
        using var cts = new CancellationTokenSource();
        var services = _CreateServices(new MiddlewareCallRecorder());
        services.AddSingleton(cts);
        services.AddScoped<IConsumeMiddleware<ConsumeContext>, AggregateBeforeNextConsumeMiddleware>();
        var pipeline = _BuildPipeline(services);

        // when
        var act = async () =>
            await pipeline.ExecuteAsync(_BuildConsumerContext(), new MiddlewarePayload("hi"), cts.Token);

        // then
        (await act.Should().ThrowAsync<OperationCanceledException>())
            .Which.InnerException.Should()
            .BeOfType<AggregateException>();
    }

    [Fact]
    public async Task should_rethrow_when_consume_middleware_swallows_outer_cancellation_and_returns_normally()
    {
        // given
        using var cts = new CancellationTokenSource();
        var recorder = new MiddlewareCallRecorder();
        var services = _CreateServices(recorder);
        services.AddSingleton(cts);
        services.AddScoped<IConsumeMiddleware<ConsumeContext>, SwallowingOuterCancellationConsumeMiddleware>();
        var pipeline = _BuildPipeline(services);

        // when
        var act = async () =>
            await pipeline.ExecuteAsync(_BuildConsumerContext(), new MiddlewarePayload("hi"), AbortToken);

        // then
        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task should_run_each_bus_middleware_once_in_priority_order_when_several_share_a_service_type()
    {
        // given: three builder-registered middleware share IConsumeMiddleware<ConsumeContext>, registered out of
        // priority order
        var recorder = new MiddlewareCallRecorder();
        var services = _CreateServices(recorder);
        var builder = new MessagingBuilder(services);
        builder.AddBusConsumeMiddleware<RecordingConsumeMiddlewareA>().WithPriority(30);
        builder.AddBusConsumeMiddleware<RecordingConsumeMiddlewareB>().WithPriority(10);
        builder.AddBusConsumeMiddleware<RecordingConsumeMiddlewareC>().WithPriority(20);
        var provider = services.BuildServiceProvider();
        var pipeline = new ConsumeMiddlewarePipeline(
            provider,
            Substitute.For<IRuntimeConsumerRegistry>(),
            provider.GetRequiredService<IMiddlewareDescriptorRegistry>()
        );

        // when
        await pipeline.ExecuteAsync(_BuildConsumerContext(), new MiddlewarePayload("hi"), AbortToken);

        // then
        recorder
            .Calls.Should()
            .Equal("B.before", "C.before", "A.before", "dispatcher", "A.after", "C.after", "B.after");
    }

    private static ServiceCollection _CreateServices(MiddlewareCallRecorder recorder)
    {
        var services = new ServiceCollection();
        services.AddSingleton(recorder);
        services.AddSingleton(new RecordingMiddlewareDispatcher(recorder));
        return services;
    }

    private static IConsumeMiddlewarePipeline _BuildPipeline(ServiceCollection services)
    {
        var runtimeRegistry = Substitute.For<IRuntimeConsumerRegistry>();
        return new ConsumeMiddlewarePipeline(services.BuildServiceProvider(), runtimeRegistry);
    }

    private static ConsumerContext _BuildConsumerContext(bool withBinding = true)
    {
        var descriptor = new ConsumerExecutorDescriptor
        {
            Lane = MessageLane.Bus,
            ConsumerType = typeof(ConsumeMiddlewarePipelineTests),
            MessageType = typeof(MiddlewarePayload),
            MessageBinding = withBinding ? ConsumeMessageBinding.For<MiddlewarePayload>() : null,
            Dispatch = static (services, _, cancellationToken) =>
                services.GetRequiredService<RecordingMiddlewareDispatcher>().DispatchAsync(cancellationToken),
            MessageName = "test.messageName",
            SubscriptionName = "test-group",
        };

        var origin = new Message(
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                [Headers.MessageId] = "msg-1",
                [Headers.MessageName] = "test.messageName",
            },
            new MiddlewarePayload("payload")
        );

        return new ConsumerContext(
            descriptor,
            new MediumMessage
            {
                StorageId = Guid.NewGuid(),
                Origin = origin,
                Content = "{}",
                Lane = MessageLane.Bus,
                Added = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
            }
        );
    }
}

internal sealed class RecordingConsumeMiddlewareA(MiddlewareCallRecorder recorder) : IConsumeMiddleware<ConsumeContext>
{
    public async ValueTask InvokeAsync(ConsumeContext context, Func<ValueTask> next)
    {
        recorder.Record("A.before");
        await next();
        recorder.Record("A.after");
    }
}

internal sealed class RecordingConsumeMiddlewareB(MiddlewareCallRecorder recorder) : IConsumeMiddleware<ConsumeContext>
{
    public async ValueTask InvokeAsync(ConsumeContext context, Func<ValueTask> next)
    {
        recorder.Record("B.before");
        await next();
        recorder.Record("B.after");
    }
}

internal sealed class RecordingConsumeMiddlewareC(MiddlewareCallRecorder recorder) : IConsumeMiddleware<ConsumeContext>
{
    public async ValueTask InvokeAsync(ConsumeContext context, Func<ValueTask> next)
    {
        recorder.Record("C.before");
        await next();
        recorder.Record("C.after");
    }
}

internal sealed class PostSuccessThrowingConsumeMiddleware(MiddlewareCallRecorder recorder)
    : IConsumeMiddleware<ConsumeContext>
{
    public async ValueTask InvokeAsync(ConsumeContext context, Func<ValueTask> next)
    {
        await next();
        recorder.Record("post-success.throw");
        throw new ObjectDisposedException(nameof(PostSuccessThrowingConsumeMiddleware));
    }
}

internal sealed class MatchingOceAfterNextConsumeMiddleware(CancellationTokenSource source)
    : IConsumeMiddleware<ConsumeContext>
{
    public async ValueTask InvokeAsync(ConsumeContext context, Func<ValueTask> next)
    {
        await next();
        await source.CancelAsync();
        throw new OperationCanceledException(source.Token);
    }
}

internal sealed class CancelAfterNextConsumeMiddleware(CancellationTokenSource source)
    : IConsumeMiddleware<ConsumeContext>
{
    public async ValueTask InvokeAsync(ConsumeContext context, Func<ValueTask> next)
    {
        await next();
        await source.CancelAsync();
    }
}

internal sealed class AggregateBeforeNextConsumeMiddleware(CancellationTokenSource source)
    : IConsumeMiddleware<ConsumeContext>
{
    public async ValueTask InvokeAsync(ConsumeContext context, Func<ValueTask> next)
    {
        await source.CancelAsync();
        throw new AggregateException(
            new InvalidOperationException("diagnostic sibling"),
            new OperationCanceledException(source.Token)
        );
    }
}

internal sealed class SwallowingOuterCancellationConsumeMiddleware(CancellationTokenSource source)
    : IConsumeMiddleware<ConsumeContext>
{
    public async ValueTask InvokeAsync(ConsumeContext context, Func<ValueTask> next)
    {
        await source.CancelAsync();
        context.SetCancellationToken(source.Token);

        try
        {
            await next();
        }
        catch (OperationCanceledException)
        {
            // The pipeline must re-check context.CancellationToken after this normal return.
        }
    }
}

internal sealed class RecordingMiddlewareDispatcher(MiddlewareCallRecorder recorder)
{
    public ValueTask DispatchAsync(CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return ValueTask.FromCanceled(cancellationToken);
        }

        recorder.Record("dispatcher");
        return ValueTask.CompletedTask;
    }
}
