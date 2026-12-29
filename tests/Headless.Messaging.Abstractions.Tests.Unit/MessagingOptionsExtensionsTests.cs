// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging;
using Headless.Testing.Tests;

namespace Tests;

public sealed class MessagingOptionsExtensionsTests : TestBase
{
    private static readonly SignalTopic<string> _Text = new("text.sent");

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_configure_once_forward_metadata_and_detach_retained_builder(bool publish)
    {
        var bus = Substitute.For<IBus>();
        var queue = Substitute.For<IQueue>();
        var calls = 0;
        Action mutateRetainedBuilder = () => { };
        using var caller = new CancellationTokenSource();

        if (publish)
        {
            await bus.PublishAsync(
                _Text,
                "message",
                options =>
                {
                    ++calls;
                    options
                        .WithCorrelationId("corr")
                        .WithCausationId("cause")
                        .WithMessageId("id")
                        .WithTenantId("tenant")
                        .WithDelay(TimeSpan.FromMinutes(1))
                        .WithHeader("source", "checkout");
                    mutateRetainedBuilder = () => options.WithHeader("source", "changed").WithTenantId("changed");
                },
                caller.Token
            );
        }
        else
        {
            await queue.EnqueueAsync(
                _Text,
                "message",
                options =>
                {
                    ++calls;
                    options
                        .WithCorrelationId("corr")
                        .WithCausationId("cause")
                        .WithMessageId("id")
                        .WithTenantId("tenant")
                        .WithDelay(TimeSpan.FromMinutes(1))
                        .WithHeader("source", "checkout");
                    mutateRetainedBuilder = () => options.WithHeader("source", "changed").WithTenantId("changed");
                },
                caller.Token
            );
        }

        mutateRetainedBuilder();
        calls.Should().Be(1);
        var arguments = (publish ? bus.ReceivedCalls() : queue.ReceivedCalls())
            .Should()
            .ContainSingle()
            .Subject.GetArguments();
        arguments.Should().HaveElementAt(0, _Text);
        arguments.Should().HaveElementAt(1, "message");
        arguments.Should().HaveElementAt(3, caller.Token);
        var optionsSnapshot = arguments[2].Should().BeAssignableTo<MessageOptions>().Subject;
        optionsSnapshot.CorrelationId.Should().Be("corr");
        optionsSnapshot.CausationId.Should().Be("cause");
        optionsSnapshot.MessageId.Should().Be("id");
        optionsSnapshot.TenantId.Should().Be("tenant");
        optionsSnapshot.Delay.Should().Be(TimeSpan.FromMinutes(1));
        optionsSnapshot.Headers!["source"].Should().Be("checkout");
        var deliveryMode = publish
            ? ((PublishOptions)optionsSnapshot).DeliveryMode
            : ((QueueOptions)optionsSnapshot).DeliveryMode;
        deliveryMode.Should().BeNull();
        (publish ? queue.ReceivedCalls() : bus.ReceivedCalls()).Should().BeEmpty();
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task should_return_original_faulted_or_canceled_task_without_precanceling_callback(
        bool publish,
        bool cancel
    )
    {
        var bus = Substitute.For<IBus>();
        var queue = Substitute.For<IQueue>();
        var callerToken = new CancellationToken(canceled: true);
        var failure = new InvalidOperationException("publisher failed");
        var original = cancel
            ? Task.FromCanceled<PublishReceipt>(callerToken)
            : Task.FromException<PublishReceipt>(failure);
        bus.PublishAsync(_Text, "message", Arg.Any<PublishOptions>(), callerToken).Returns(original);
        queue.EnqueueAsync(_Text, "message", Arg.Any<QueueOptions>(), callerToken).Returns(original);
        var calls = 0;

        var result = publish
            ? bus.PublishAsync(
                _Text,
                "message",
                _ =>
                {
                    ++calls;
                },
                callerToken
            )
            : queue.EnqueueAsync(
                _Text,
                "message",
                _ =>
                {
                    ++calls;
                },
                callerToken
            );

        calls.Should().Be(1);
        result.Should().BeSameAs(original);
        Func<Task<PublishReceipt>> observe = () => result;
        if (cancel)
        {
            await observe.Should().ThrowAsync<OperationCanceledException>();
        }
        else
        {
            (await observe.Should().ThrowAsync<InvalidOperationException>()).Which.Should().BeSameAs(failure);
        }
    }

    [Fact]
    public void should_guard_null_receivers_and_callbacks_before_user_code_or_submission()
    {
        var bus = Substitute.For<IBus>();
        var queue = Substitute.For<IQueue>();
        IBus nullBus = null!;
        IQueue nullQueue = null!;
        var callbacks = 0;
        Action missingBus = () =>
            _ = nullBus.PublishAsync(
                _Text,
                "message",
                _ =>
                {
                    ++callbacks;
                },
                AbortToken
            );
        Action missingQueue = () =>
            _ = nullQueue.EnqueueAsync(
                _Text,
                "message",
                _ =>
                {
                    ++callbacks;
                },
                AbortToken
            );
        Action missingPublishCallback = () => _ = bus.PublishAsync(_Text, "message", configure: null!, AbortToken);
        Action missingQueueCallback = () => _ = queue.EnqueueAsync(_Text, "message", configure: null!, AbortToken);

        missingBus.Should().Throw<ArgumentNullException>().WithParameterName("bus");
        missingQueue.Should().Throw<ArgumentNullException>().WithParameterName("queue");
        missingPublishCallback.Should().Throw<ArgumentNullException>().WithParameterName("configure");
        missingQueueCallback.Should().Throw<ArgumentNullException>().WithParameterName("configure");
        callbacks.Should().Be(0);
        bus.ReceivedCalls().Should().BeEmpty();
        queue.ReceivedCalls().Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void should_propagate_callback_or_enumeration_failure_without_submission(bool failEnumeration)
    {
        var bus = Substitute.For<IBus>();
        var queue = Substitute.For<IQueue>();
        var failure = new InvalidOperationException("configuration failed");
        IEnumerable<KeyValuePair<string, string?>> headers()
        {
            yield return new("source", "checkout");
            throw failure;
        }
        Action publish = () =>
            _ = bus.PublishAsync(
                _Text,
                "message",
                options =>
                {
                    if (failEnumeration)
                    {
                        options.WithHeaders(headers());
                    }

                    throw failure;
                },
                AbortToken
            );
        Action enqueue = () =>
            _ = queue.EnqueueAsync(
                _Text,
                "message",
                options =>
                {
                    if (failEnumeration)
                    {
                        options.WithHeaders(headers());
                    }

                    throw failure;
                },
                AbortToken
            );

        publish.Should().Throw<InvalidOperationException>().Which.Should().BeSameAs(failure);
        enqueue.Should().Throw<InvalidOperationException>().Which.Should().BeSameAs(failure);
        bus.ReceivedCalls().Should().BeEmpty();
        queue.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task should_accept_typed_null_payloads_and_use_fresh_empty_builders()
    {
        var bus = Substitute.For<IBus>();
        var queue = Substitute.For<IQueue>();
        await bus.PublishAsync<string>(_Text, null, options => options.WithTenantId("tenant"), AbortToken);
        await queue.EnqueueAsync<string>(_Text, null, options => options.WithTenantId("tenant"), AbortToken);

        await bus.PublishAsync<string>(_Text, null, _ => { }, AbortToken);
        await queue.EnqueueAsync<string>(_Text, null, _ => { }, AbortToken);

        await bus.Received(1)
            .PublishAsync<string>(
                _Text,
                null,
                Arg.Is<PublishOptions>(options => options == new PublishOptions()),
                AbortToken
            );
        await queue
            .Received(1)
            .EnqueueAsync<string>(
                _Text,
                null,
                Arg.Is<QueueOptions>(options => options == new QueueOptions()),
                AbortToken
            );
    }
}
