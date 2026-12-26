// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging;
using Headless.Testing.Tests;
using Microsoft.Extensions.Options;
using Tests.Guarantees;
using Tests.Simulation;

namespace Tests.Registration;

/// <summary>
/// Options that cannot run safely stop the real host at startup, on the simulated broker: the validation error names
/// the setting, and no consumer subscribes or receives before it.
/// </summary>
public sealed class StartupValidationTests : TestBase
{
    [Fact]
    [Guarantee("MSG-REG-01")]
    public async Task should_fail_startup_before_any_consumer_subscribes_when_the_dispatch_timeout_is_not_above_the_inline_burst()
    {
        // given: three publish attempts of up to two minutes each, which a five-minute dispatch lease cannot cover
        var broker = new SimulatedBroker(new SimulationClock());
        var probe = new PipelineProbe();

        // when
        var start = () =>
            PipelineHosts.StartAsync(
                probe,
                AbortToken,
                static setup =>
                {
                    setup.Options.TransportPublishTimeout = TimeSpan.FromMinutes(2);
                    setup.Options.RetryPolicy.DispatchTimeout = TimeSpan.FromMinutes(5);
                    setup.Options.RetryPolicy.RetryStrategy.MaxRetryAttempts = 2;
                },
                broker
            );

        // then
        (await start.Should().ThrowAsync<OptionsValidationException>())
            .Which.Message.Should()
            .Contain("DispatchTimeout");
        broker.SubscriptionsFor(MessageLane.Queue, PipelineOrder.Name).Should().BeEmpty();
        broker
            .Events.Should()
            .NotContain(e => e.Kind == BrokerEventKind.Delivered || e.Kind == BrokerEventKind.ReceiveFailed);
    }

    [Fact]
    public async Task should_fail_startup_before_any_consumer_subscribes_when_the_message_name_prefix_ends_with_a_dot()
    {
        // given: the framework adds the dot itself, so this prefix would subscribe the consumer to "prod..{name}"
        var broker = new SimulatedBroker(new SimulationClock());

        // when
        var start = () =>
            PipelineHosts.StartAsync(
                new PipelineProbe(),
                AbortToken,
                static setup => setup.Options.MessageNamePrefix = "prod.",
                broker
            );

        // then
        (await start.Should().ThrowAsync<OptionsValidationException>())
            .Which.Message.Should()
            .Contain(nameof(MessagingOptions.MessageNamePrefix));
        broker.SubscriptionsFor(MessageLane.Queue, $"prod..{PipelineOrder.Name}").Should().BeEmpty();
    }

    [Fact]
    public async Task should_fail_startup_before_any_consumer_subscribes_when_the_prefix_makes_a_message_name_too_long()
    {
        // given: the prefix and the name each fit in 200 characters, but joined by the dot they have 201
        var broker = new SimulatedBroker(new SimulationClock());
        var prefix = new string('p', 200 - PipelineOrder.Name.Length);

        // when
        var start = () =>
            PipelineHosts.StartAsync(
                new PipelineProbe(),
                AbortToken,
                setup => setup.Options.MessageNamePrefix = prefix,
                broker
            );

        // then
        (await start.Should().ThrowAsync<ArgumentException>())
            .Which.Message.Should()
            .Contain("maximum length of 200")
            .And.Contain(nameof(MessagingOptions.MessageNamePrefix));
        broker.SubscriptionsFor(MessageLane.Queue, $"{prefix}.{PipelineOrder.Name}").Should().BeEmpty();
    }
}
