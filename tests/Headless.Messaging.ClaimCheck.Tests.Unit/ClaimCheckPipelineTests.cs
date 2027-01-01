// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using Headless.Blobs;
using Headless.Messaging;
using Headless.Messaging.ClaimCheck.Internal;
using Headless.Primitives;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Tests.Simulation;

namespace Tests;

/// <summary>
/// The package on the real pipeline, against the simulated broker and store and an in-memory blob store: a large body
/// reaches the consumer whole while only its reference is stored and sent, a body that is gone ends the message, and
/// the route declaration and replay window come from the application's own registration.
/// </summary>
public sealed class ClaimCheckPipelineTests : TestBase
{
    private const int _Threshold = 64 * 1024;

    private readonly InMemoryBlobStorage _storage = new();
    private readonly ReportProbe _probe = new();

    [Fact]
    public async Task should_hand_the_consumer_a_one_megabyte_body_while_storing_and_sending_only_its_reference()
    {
        // given
        await using var host = await _StartAsync();
        var content = new string('x', 1024 * 1024);

        // when
        await _EnqueueAsync(host, "report-1", content);
        var received = await _probe.WhenReceivedAsync().WaitAsync(AbortToken);

        // then
        received.Content.Should().Be(content);
        var (container, path) = _storage.Keys.Should().ContainSingle().Subject;
        container.Should().Be("claims");
        ClaimCheckBlobPath.IsClaimPath(path).Should().BeTrue();
        var rows = await _RowsAsync(host);
        rows.Should().HaveCount(2).And.OnlyContain(static row => row.Content!.Length < _Threshold);
    }

    [Fact]
    public async Task should_send_a_body_within_the_threshold_inline()
    {
        // given
        await using var host = await _StartAsync();

        // when
        await _EnqueueAsync(host, "report-1", "small");
        var received = await _probe.WhenReceivedAsync().WaitAsync(AbortToken);

        // then
        received.Content.Should().Be("small");
        _storage.Keys.Should().BeEmpty();
    }

    [Fact]
    public async Task should_end_the_message_without_running_the_consumer_when_its_body_is_gone()
    {
        // given: the store accepts the body but keeps nothing, as one deleted before the consumer runs
        _storage.DiscardUploads = true;
        await using var host = await _StartAsync();

        // when
        await _EnqueueAsync(host, "report-1", new string('x', _Threshold + 1));
        var terminal = await _probe.WhenTerminalAsync().WaitAsync(AbortToken);

        // then
        terminal.Exception!.InnerException.Should().BeOfType<MessageClaimCheckException>();
        _probe.Received.Should().BeEmpty();
        var row = (await _RowsAsync(host, MessageType.Subscribe)).Should().ContainSingle().Subject;
        row.StatusName.Should().Be(StatusName.Failed);
        var stored = await host.Storage.GetMonitoringApi().GetReceivedMessageAsync(row.StorageId, AbortToken);
        stored!.FailureFingerprint.Should().Be(MessagingFailureFingerprints.ClaimCheckMissing);
    }

    [Fact]
    public async Task should_merge_two_declarations_of_one_route_with_the_same_threshold()
    {
        // when
        var start = async () =>
        {
            await using var host = await _StartAsync(services =>
                services.ConfigureMessaging(static messaging => _Declare(messaging, _Threshold))
            );
        };

        // then
        await start.Should().NotThrowAsync();
    }

    [Fact]
    public async Task should_refuse_two_declarations_of_one_route_with_different_thresholds()
    {
        // when
        var start = async () =>
        {
            await using var host = await _StartAsync(services =>
                services.ConfigureMessaging(static messaging => _Declare(messaging, _Threshold * 2))
            );
        };

        // then
        (await start.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("conflicting");
    }

    [Fact]
    public async Task should_reject_a_threshold_that_is_not_positive()
    {
        // when
        var start = async () =>
        {
            await using var host = await _StartAsync(threshold: 0);
        };

        // then
        await start.Should().ThrowAsync<ArgumentOutOfRangeException>();
    }

    // The replay window counts the longest inbox retention of a claimed message's consumers, plus its delivery deadline.
    [Fact]
    public async Task should_size_the_replay_window_from_the_consumers_and_routes_the_application_registered()
    {
        // given
        await using var host = await _StartAsync(
            configure: static setup =>
                setup.Tune(ReportConsumer.Identity, static consumer => consumer.InboxRetention(TimeSpan.FromDays(45))),
            deliverWithin: TimeSpan.FromHours(2)
        );

        // when
        var window = host.GetRequiredService<ClaimCheckReplayWindow>().Value;

        // then
        window.Should().Be(TimeSpan.FromDays(45) + TimeSpan.FromHours(2));
    }

    // The publisher declares the threshold, so a consumer-only host declares no claimed route, yet its inbox rows
    // refer to claimed bodies its cleanup pass could delete.
    [Fact]
    public async Task should_count_the_inbox_retention_of_a_consumer_whose_route_this_host_does_not_claim()
    {
        // given
        await using var host = await _StartAsync(
            configure: static setup =>
                setup.Tune(ReportConsumer.Identity, static consumer => consumer.InboxRetention(TimeSpan.FromDays(45))),
            claimed: false
        );

        // when
        var window = host.GetRequiredService<ClaimCheckReplayWindow>().Value;

        // then
        window.Should().Be(TimeSpan.FromDays(45));
    }

    [Fact]
    public async Task should_fail_startup_with_invalid_operation_when_deliver_within_is_max_value()
    {
        // given
        await using var host = await _StartAsync(deliverWithin: TimeSpan.MaxValue);
        var validator = host
            .Services.GetServices<Headless.Hosting.IHeadlessStartupValidator>()
            .OfType<ClaimCheckStartupValidator>()
            .Single();

        // when
        var validate = () => validator.ValidateAsync(AbortToken);

        // then
        (await validate.Should().ThrowAsync<InvalidOperationException>())
            .Which.Message.Should()
            .Contain("ClaimCheckOptions.Retention");
    }

    private Task<SimulationHost> _StartAsync(
        Action<IServiceCollection>? configureServices = null,
        Action<MessagingSetupBuilder>? configure = null,
        int threshold = _Threshold,
        TimeSpan? deliverWithin = null,
        bool claimed = true
    )
    {
        return SimulationHost.StartAsync(
            setup =>
            {
                setup.AddModule<ReportModule>();
                setup.Options.RetryPolicy.OnTerminal = _probe.RecordTerminalAsync;
                setup.UseClaimCheck(static options =>
                {
                    options.Container = "claims";
                    options.Retention = TimeSpan.FromDays(60);
                });
                configure?.Invoke(setup);
            },
            services =>
            {
                services.AddSingleton<IBlobStorage>(_storage);
                services.AddSingleton(_probe);
                services.ConfigureMessaging(messaging => _Declare(messaging, threshold, deliverWithin, claimed));
                configureServices?.Invoke(services);
            },
            broker: null,
            AbortToken
        );
    }

    private static void _Declare(
        MessagingContributionBuilder messaging,
        int threshold,
        TimeSpan? deliverWithin = null,
        bool claimed = true
    )
    {
        var contract = messaging.Message(Report.Topic, MessageLanes.Queue);
        if (deliverWithin is { } deadline)
        {
            contract.DeliverWithin(deadline);
        }

        if (claimed)
        {
            contract.OnQueue(queue => queue.ClaimCheck(threshold));
        }
    }

    private static async Task _EnqueueAsync(SimulationHost host, string id, string content)
    {
        await using var scope = host.Services.CreateAsyncScope();
        await scope
            .ServiceProvider.GetRequiredService<IQueue>()
            .EnqueueAsync(Report.Topic, new Report(id, content), AbortToken);
    }

    private static async Task<IReadOnlyList<MessageView>> _RowsAsync(
        SimulationHost host,
        MessageType? messageType = null
    )
    {
        var rows = new List<MessageView>();
        foreach (var type in messageType is { } only ? [only] : new[] { MessageType.Publish, MessageType.Subscribe })
        {
            var page = await host
                .Storage.GetMonitoringApi()
                .GetMessagesAsync(
                    new MessageQuery
                    {
                        MessageType = type,
                        Name = Report.Name,
                        CurrentPage = 0,
                        PageSize = 10,
                    },
                    AbortToken
                );
            rows.AddRange(page.Items);
        }

        return rows;
    }
}

/// <summary>A queue message whose body the tests make large or small.</summary>
public sealed record Report(string Id, string Content)
{
    public const string Name = "tests.claim-check.report";

    public static readonly SignalTopic<Report> Topic = new(Name);
}

/// <summary>Hands every <see cref="Report"/> to the test's probe.</summary>
public sealed class ReportConsumer(ReportProbe probe) : IConsume<Report>
{
    public const string Identity = "tests.claim-check.reports";

    public ValueTask<Result> ConsumeAsync(ConsumeContext<Report> context, CancellationToken cancellationToken)
    {
        probe.Record(context.Message);
        return ValueTask.FromResult(Result.Success);
    }
}

public sealed class ReportModule : IMessagingModule
{
    public static void Register(MessagingCatalogBuilder catalog)
    {
        catalog.AddTopic(Report.Topic);

        catalog.AddQueueConsumer<ReportConsumer, Report>(
            ReportConsumer.Identity,
            static (services, context, cancellationToken) =>
                ActivatorUtilities
                    .CreateInstance<ReportConsumer>(services)
                    .ConsumeAsync((ConsumeContext<Report>)context, cancellationToken)
        );
    }
}

/// <summary>What the consumer received and what ended terminally, each awaitable.</summary>
public sealed class ReportProbe
{
    private readonly ConcurrentQueue<Report> _received = new();

    private readonly TaskCompletionSource<Report> _firstReceived = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );

    private readonly TaskCompletionSource<TerminalMessageInfo> _firstTerminal = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );

    public IReadOnlyList<Report> Received => [.. _received];

    public Task<Report> WhenReceivedAsync() => _firstReceived.Task;

    public Task<TerminalMessageInfo> WhenTerminalAsync() => _firstTerminal.Task;

    internal void Record(Report report)
    {
        _received.Enqueue(report);
        _firstReceived.TrySetResult(report);
    }

    internal Task RecordTerminalAsync(TerminalMessageInfo info, CancellationToken _)
    {
        _firstTerminal.TrySetResult(info);
        return Task.CompletedTask;
    }
}
