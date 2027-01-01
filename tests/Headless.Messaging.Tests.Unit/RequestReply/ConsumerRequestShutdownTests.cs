// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Tests.Guarantees;
using Tests.Simulation;

namespace Tests.RequestReply;

/// <summary>
/// A consumer that is sending a request when its own host stops, on the real pipeline against the simulated broker and a
/// store that outlives the host.
/// </summary>
[Collection(RequestReplyCollection.Name)]
public sealed class ConsumerRequestShutdownTests : TestBase
{
    private const string _OrderId = "order-1";

    // The cut-off attempt keeps its lease until the dispatch timeout runs out; one poll later the row is claimable.
    private static readonly TimeSpan _PastLease = TimeSpan.FromMinutes(5) + PipelineHosts.PollInterval;

    [Fact]
    [Guarantee("MSG-SHUT-04")]
    public async Task should_record_no_failed_attempt_when_the_host_stops_while_a_consumer_is_sending_a_request()
    {
        // given: the first attempt sends a request whose confirm the broker withholds. It passes no token, so only the
        // stop can end it
        SimulationHost? running = null;
        var probe = new PipelineProbe
        {
            Behavior = async (_, attempt, _) =>
            {
                if (attempt == 1)
                {
                    running!.Faults.HangPublishes(1);
                    _ = await running
                        .GetRequiredService<IRequestClient>()
                        .RequestAsync<ExpiringQuoteRequest, ExpiringQuote>(
                            ExpiringQuoteRequest.Topic,
                            new ExpiringQuoteRequest("sku-1"),
                            cancellationToken: CancellationToken.None
                        );
                }
            },
        };
        await using var host = await PipelineHosts.StartAsync(
            probe,
            AbortToken,
            _ConfigureRequests,
            configureServices: _DeclareQuote
        );
        running = host;
        await host.EnqueueAsync(_OrderId, AbortToken);
        await host.WithinBoundAsync(
            host.Broker.WaitForEventAsync(e => e.Kind == BrokerEventKind.PublishHung, AbortToken),
            AbortToken
        );

        // when: the clock stands still, so a stop that waited for the confirm would run into the simulator's stall check
        await host.StopAsync(AbortToken);

        // then: the attempt wrote no failure and fired no OnTerminal
        probe
            .Timeline.Should()
            .ContainSingle(entry => entry.Contains(nameof(RequestAbortedException), StringComparison.Ordinal));
        var cutOff = (await host.ReceivedRowsAsync(AbortToken)).Should().ContainSingle().Subject;
        cutOff.StatusName.Should().NotBe(StatusName.Failed).And.NotBe(StatusName.Succeeded);
        cutOff.Retries.Should().Be(0, "a request the stop cut off is not a failed attempt");
        host.Storage.CallsFinished(StorageOperation.ChangeReceiveRetryState).Should().Be(0);
        host.Storage.CallsFinished(StorageOperation.ChangeReceiveState).Should().Be(0);
        probe.Exhausted.Should().BeEmpty();

        // and: the restarted host picks the row up once its lease is gone
        await using var restarted = await PipelineHosts.RestartAsync(
            host,
            probe,
            AbortToken,
            _ConfigureRequests,
            _DeclareQuote
        );
        await restarted.RunRetryPickupAsync(_PastLease, AbortToken);
        await restarted.WithinBoundAsync(probe.WhenCompletedAsync(_OrderId, 1), AbortToken);
        probe.Attempts(_OrderId).Should().Be(2);
        probe.Exhausted.Should().BeEmpty();
    }

    private static void _ConfigureRequests(MessagingSetupBuilder setup) => setup.AddRequestReply();

    private static void _DeclareQuote(IServiceCollection services) =>
        services.ConfigureMessaging(messaging =>
        {
            messaging.Message(ExpiringQuoteRequest.Topic, MessageLanes.Queue);
            messaging.Message(ExpiringQuote.Topic, MessageLanes.Queue, ExpiringQuote.Version);
        });
}
