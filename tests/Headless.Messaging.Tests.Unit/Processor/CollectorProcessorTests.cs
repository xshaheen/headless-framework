// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Headless.Coordination;
using Headless.Messaging;
using Headless.Messaging.Internal;
using Headless.Messaging.Persistence;
using Headless.Messaging.Processor;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Tests.Helpers;

namespace Tests.Processor;

public sealed class CollectorProcessorTests : TestBase
{
    [Fact]
    public async Task should_visit_history_before_repeating_a_busy_published_batch()
    {
        var storage = Substitute.For<IDataStorage>();
        var clock = new TimerSignalingFakeTimeProvider();
        var waits = new List<TimeSpan>();
        var visits = new List<string>();
        var publishedCalls = 0;
        storage
            .DeleteExpiresAsync("published", Arg.Any<DateTimeOffset>(), 1000, AbortToken)
            .Returns(_ =>
            {
                visits.Add("published");
                if (++publishedCalls == 2)
                {
                    throw new InvalidOperationException("bounded stop");
                }

                return 1000;
            });
        storage
            .DeleteExpiresAsync("received", Arg.Any<DateTimeOffset>(), 1000, AbortToken)
            .Returns(_ =>
            {
                visits.Add("received");
                return 0;
            });
        storage
            .DeleteExpiredInboxAuditsAsync(Arg.Any<InboxHistoryRetentionCutoffs>(), 1000, AbortToken)
            .Returns(_ =>
            {
                visits.Add("audits");
                return 0;
            });
        storage
            .DeleteExpiredInboxReceiptsAsync(Arg.Any<InboxHistoryRetentionCutoffs>(), 1000, AbortToken)
            .Returns(_ =>
            {
                visits.Add("receipts");
                return 0;
            });
        await using var provider = _CreateProvider(storage, clock);
        await using var context = new ProcessingContext(provider, clock, AbortToken);
        using var sut = _CreateCollector(provider);

        var act = () => _RunAsync(sut, context, clock, waits);
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("bounded stop");

        visits.Should().Equal("published", "received", "audits", "receipts", "published");
        waits.Should().Equal(TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task should_reuse_provider_cutoffs_across_rounds_while_scheduling_clock_advances()
    {
        var storage = Substitute.For<IDataStorage>();
        var clock = new TimerSignalingFakeTimeProvider();
        var waits = new List<TimeSpan>();
        var messageCutoff = clock.GetUtcNow();
        var providerNow = messageCutoff.AddDays(-5);
        var cutoffs = new InboxHistoryRetentionCutoffs(
            providerNow.AddDays(-7),
            providerNow.AddDays(-90),
            providerNow.AddDays(-7),
            providerNow.AddDays(-30)
        );
        storage.GetInboxHistoryRetentionCutoffsAsync(AbortToken).Returns(cutoffs);
        storage.DeleteExpiredInboxAuditsAsync(cutoffs, 1000, AbortToken).Returns(1000, 0);
        storage.DeleteExpiredInboxReceiptsAsync(cutoffs, 1000, AbortToken).Returns(1000, 0);
        await using var provider = _CreateProvider(storage, clock);
        await using var context = new ProcessingContext(provider, clock, AbortToken);

        using var sut = _CreateCollector(provider);
        await _RunAsync(sut, context, clock, waits);

        await storage.Received(1).GetInboxHistoryRetentionCutoffsAsync(AbortToken);
        await storage.Received(2).DeleteExpiredInboxAuditsAsync(cutoffs, 1000, AbortToken);
        await storage.Received(2).DeleteExpiredInboxReceiptsAsync(cutoffs, 1000, AbortToken);
        await storage.Received(2).DeleteExpiresAsync("published", messageCutoff, 1000, AbortToken);
        await storage.Received(2).DeleteExpiresAsync("received", messageCutoff, 1000, AbortToken);
        waits.Should().Equal(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(37));
        clock.GetUtcNow().Should().BeAfter(messageCutoff);
    }

    [Fact]
    public async Task should_visit_all_empty_categories_then_wait_for_configured_interval()
    {
        var storage = Substitute.For<IDataStorage>();
        var clock = new TimerSignalingFakeTimeProvider();
        var waits = new List<TimeSpan>();
        await using var provider = _CreateProvider(storage, clock);
        await using var context = new ProcessingContext(provider, clock, AbortToken);

        using var sut = _CreateCollector(provider);
        await _RunAsync(sut, context, clock, waits);

        await storage.Received(1).DeleteExpiresAsync("published", Arg.Any<DateTimeOffset>(), 1000, AbortToken);
        await storage.Received(1).DeleteExpiresAsync("received", Arg.Any<DateTimeOffset>(), 1000, AbortToken);
        await storage
            .Received(1)
            .DeleteExpiredInboxAuditsAsync(Arg.Any<InboxHistoryRetentionCutoffs>(), 1000, AbortToken);
        await storage
            .Received(1)
            .DeleteExpiredInboxReceiptsAsync(Arg.Any<InboxHistoryRetentionCutoffs>(), 1000, AbortToken);
        waits.Should().Equal(TimeSpan.FromSeconds(37));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1000)]
    public async Task should_not_start_next_batch_when_cancelled(int deletedCount)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        var cancellationToken = cancellation.Token;
        var storage = Substitute.For<IDataStorage>();
        var clock = new TimerSignalingFakeTimeProvider();
        storage
            .DeleteExpiresAsync("published", Arg.Any<DateTimeOffset>(), 1000, cancellationToken)
            .Returns<ValueTask<int>>(async _ =>
            {
                await cancellation.CancelAsync();
                return deletedCount;
            });
        await using var provider = _CreateProvider(storage, clock);
        await using var context = new ProcessingContext(provider, clock, cancellation.Token);

        using var sut = _CreateCollector(provider);
        var act = () => _RunAsync(sut, context, clock);
        await act.Should().ThrowAsync<OperationCanceledException>();

        await storage
            .DidNotReceive()
            .DeleteExpiresAsync("received", Arg.Any<DateTimeOffset>(), 1000, cancellation.Token);
        await storage
            .DidNotReceive()
            .DeleteExpiredInboxAuditsAsync(Arg.Any<InboxHistoryRetentionCutoffs>(), 1000, cancellation.Token);
        await storage
            .DidNotReceive()
            .DeleteExpiredInboxReceiptsAsync(Arg.Any<InboxHistoryRetentionCutoffs>(), 1000, cancellation.Token);
    }

    [Fact]
    public async Task should_log_history_failure_and_allow_infinite_retry_processor_to_retry()
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        var cancellationToken = cancellation.Token;
        var storage = Substitute.For<IDataStorage>();
        var clock = new TimerSignalingFakeTimeProvider();
        var waits = new List<TimeSpan>();
        var logger = Substitute.For<ILogger<CollectorProcessor>>();
        logger.IsEnabled(Arg.Any<LogLevel>()).Returns(true);
        var failure = new InvalidOperationException("history unavailable");
        var calls = 0;
        storage
            .DeleteExpiredInboxAuditsAsync(Arg.Any<InboxHistoryRetentionCutoffs>(), 1000, cancellationToken)
            .Returns<ValueTask<int>>(async _ =>
            {
                if (++calls == 1)
                {
                    throw failure;
                }

                await cancellation.CancelAsync();
                return 0;
            });
        await using var provider = _CreateProvider(storage, clock);
        await using var context = new ProcessingContext(provider, clock, cancellation.Token);
        using var collector = new CollectorProcessor(logger, Options.Create(new MessagingOptions()), provider);

        await _RunAsync(new InfiniteRetryProcessor(collector, LoggerFactory), context, clock, waits);

        calls.Should().Be(2);
        await storage.Received(2).GetInboxHistoryRetentionCutoffsAsync(cancellation.Token);
        await storage
            .DidNotReceive()
            .DeleteExpiredInboxReceiptsAsync(Arg.Any<InboxHistoryRetentionCutoffs>(), 1000, cancellation.Token);
        waits
            .Should()
            .ContainSingle()
            .Which.Should()
            .BeGreaterThanOrEqualTo(TimeSpan.FromSeconds(1))
            .And.BeLessThan(TimeSpan.FromSeconds(1.25));
        var error = logger
            .ReceivedCalls()
            .Single(call =>
                string.Equals(call.GetMethodInfo().Name, "Log", StringComparison.Ordinal)
                && (LogLevel)call.GetArguments()[0]! == LogLevel.Error
            );
        error.GetArguments()[3].Should().BeSameAs(failure);
        error.GetArguments()[2]!.ToString().Should().Contain("category InboxAudits");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_clean_only_the_stores_whose_duty_this_host_holds(bool holdsPrimary)
    {
        // given a primary storage and one additional outbox, of which this host holds exactly one
        var storage = AdditionalOutboxDoubles.CreateRelationalStorage("orders");
        var billing = AdditionalOutboxDoubles.CreateOutbox("billing");
        var election = new ScriptedDutyElection(
            holdsPrimary ? CollectorProcessor.PrimaryDuty : CollectorProcessor.OutboxDutyPrefix + "billing"
        );
        var clock = new TimerSignalingFakeTimeProvider();
        var waits = new List<TimeSpan>();
        await using var provider = _CreateProvider(
            storage,
            clock,
            election,
            AdditionalOutboxDoubles.CreateOutboxes(storage, billing)
        );
        await using var context = new ProcessingContext(provider, clock, AbortToken);

        // when
        using var sut = _CreateCollector(provider);
        await _RunAsync(sut, context, clock, waits);

        // then
        election.Declared.Should().BeEquivalentTo(CollectorProcessor.PrimaryDuty, "messaging.collector:billing");
        await storage
            .Received(holdsPrimary ? 1 : 0)
            .DeleteExpiresAsync("published", Arg.Any<DateTimeOffset>(), 1000, AbortToken);
        await storage.Received(holdsPrimary ? 1 : 0).GetInboxHistoryRetentionCutoffsAsync(AbortToken);
        await billing
            .Storage.Received(holdsPrimary ? 0 : 1)
            .DeleteExpiresAsync("billing.published", Arg.Any<DateTimeOffset>(), 1000, AbortToken);
        waits.Should().Equal(TimeSpan.FromSeconds(37));
    }

    [Fact]
    public async Task should_clean_an_outbox_whose_name_is_longer_than_a_duty_name_allows()
    {
        // given an outbox name that would overflow the election's duty-name limit
        var storage = AdditionalOutboxDoubles.CreateRelationalStorage("orders");
        var outbox = AdditionalOutboxDoubles.CreateOutbox("archive", name: new string('a', 300));
        var clock = new TimerSignalingFakeTimeProvider();
        await using var provider = _CreateProvider(
            storage,
            clock,
            new LocalClusterDutyElection(),
            AdditionalOutboxDoubles.CreateOutboxes(storage, outbox)
        );
        await using var context = new ProcessingContext(provider, clock, AbortToken);

        // when
        using var sut = _CreateCollector(provider);
        await _RunAsync(sut, context, clock);

        // then
        await outbox
            .Storage.Received(1)
            .DeleteExpiresAsync("archive.published", Arg.Any<DateTimeOffset>(), 1000, AbortToken);
    }

    [Fact]
    public async Task should_pause_between_passes_when_it_holds_no_duty_even_with_a_zero_interval()
    {
        // given
        var storage = Substitute.For<IDataStorage>();
        var clock = new TimerSignalingFakeTimeProvider();
        var waits = new List<TimeSpan>();
        await using var provider = _CreateProvider(storage, clock, new ScriptedDutyElection());
        await using var context = new ProcessingContext(provider, clock, AbortToken);
        using var sut = new CollectorProcessor(
            NullLogger<CollectorProcessor>.Instance,
            Options.Create(new MessagingOptions { CleanupInterval = TimeSpan.Zero }),
            provider
        );

        // when
        await _RunAsync(sut, context, clock, waits);

        // then
        await storage.DidNotReceive().DeleteExpiresAsync("published", Arg.Any<DateTimeOffset>(), 1000, AbortToken);
        waits.Should().Equal(TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task should_keep_cleaning_the_other_stores_when_one_outbox_duty_fails()
    {
        // given an election that cannot declare the "broken" outbox's duty
        var storage = AdditionalOutboxDoubles.CreateRelationalStorage("orders");
        var broken = AdditionalOutboxDoubles.CreateOutbox("broken");
        var billing = AdditionalOutboxDoubles.CreateOutbox("billing");
        var clock = new TimerSignalingFakeTimeProvider();
        await using var provider = _CreateProvider(
            storage,
            clock,
            new FailingOutboxDutyElection(CollectorProcessor.OutboxDutyPrefix + "broken"),
            AdditionalOutboxDoubles.CreateOutboxes(storage, broken, billing)
        );
        await using var context = new ProcessingContext(provider, clock, AbortToken);

        // when
        using var sut = _CreateCollector(provider);
        await _RunAsync(sut, context, clock);

        // then
        await billing
            .Storage.Received(1)
            .DeleteExpiresAsync("billing.published", Arg.Any<DateTimeOffset>(), 1000, AbortToken);
        await storage.Received(1).DeleteExpiresAsync("published", Arg.Any<DateTimeOffset>(), 1000, AbortToken);
    }

    [Fact]
    public async Task should_record_progress_after_each_completed_round()
    {
        // given a first round that deletes a full published batch and finishes every category, then a second round
        // where published throws
        var storage = Substitute.For<IDataStorage>();
        var publishedCalls = 0;
        storage
            .DeleteExpiresAsync("published", Arg.Any<DateTimeOffset>(), 1000, AbortToken)
            .Returns(_ => ++publishedCalls == 2 ? throw new InvalidOperationException("store unavailable") : 1000);
        var election = new ScriptedDutyElection(CollectorProcessor.PrimaryDuty);
        var clock = new TimerSignalingFakeTimeProvider();
        await using var provider = _CreateProvider(storage, clock, election);
        await using var context = new ProcessingContext(provider, clock, AbortToken);

        // when
        using var sut = _CreateCollector(provider);
        var act = () => _RunAsync(sut, context, clock);

        // then the completed first round counts, and the failed second round does not
        await act.Should().ThrowAsync<InvalidOperationException>();
        election.ProgressOf(CollectorProcessor.PrimaryDuty).Should().Be(1);
    }

    [Fact]
    public async Task should_not_record_progress_when_a_later_category_fails_after_an_earlier_one_succeeded()
    {
        // given Published succeeds while Received throws on every pass
        var storage = Substitute.For<IDataStorage>();
        storage
            .DeleteExpiresAsync("received", Arg.Any<DateTimeOffset>(), 1000, AbortToken)
            .Returns<int>(_ => throw new InvalidOperationException("received table unavailable"));
        var election = new ScriptedDutyElection(CollectorProcessor.PrimaryDuty);
        var clock = new TimerSignalingFakeTimeProvider();
        await using var provider = _CreateProvider(storage, clock, election);
        await using var context = new ProcessingContext(provider, clock, AbortToken);

        // when
        using var sut = _CreateCollector(provider);
        var act = () => _RunAsync(sut, context, clock);

        // then no progress is recorded, so a standby can take over the failing collector
        await act.Should().ThrowAsync<InvalidOperationException>();
        election.ProgressOf(CollectorProcessor.PrimaryDuty).Should().Be(0);
    }

    [Fact]
    public async Task should_clean_a_process_local_primary_storage_whoever_holds_the_duty()
    {
        // given an in-memory primary storage and an election this host holds nothing in
        var storage = Substitute.For<IDataStorage>();
        var capabilities = Substitute.For<IMessagingCapabilityModel>();
        capabilities.StorageInboxGuarantee.Returns(InboxGuarantee.ProcessLocal);
        var election = new ScriptedDutyElection();
        var clock = new TimerSignalingFakeTimeProvider();
        await using var provider = _CreateProvider(storage, clock, election, capabilities: capabilities);
        await using var context = new ProcessingContext(provider, clock, AbortToken);

        // when
        using var sut = _CreateCollector(provider);
        await _RunAsync(sut, context, clock);

        // then
        await storage.Received(1).DeleteExpiresAsync("published", Arg.Any<DateTimeOffset>(), 1000, AbortToken);
        election.Declared.Should().BeEmpty();
    }

    [Fact]
    public async Task should_withdraw_its_duties_when_it_stops()
    {
        // given a collector that declared its duty on its first cycle
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        var storage = Substitute.For<IDataStorage>();
        var election = new ScriptedDutyElection(CollectorProcessor.PrimaryDuty);
        var clock = new TimerSignalingFakeTimeProvider();
        await using var provider = _CreateProvider(storage, clock, election);
        await using var context = new ProcessingContext(provider, clock, cancellation.Token);
        using var sut = _CreateCollector(provider);
        await _RunAsync(sut, context, clock);
        election.Declared.Should().ContainSingle();

        // when
        await cancellation.CancelAsync();
        var act = () => _RunAsync(sut, context, clock);

        // then
        await act.Should().ThrowAsync<OperationCanceledException>();
        election.Declared.Should().BeEmpty();
    }

    [Fact]
    public async Task should_withdraw_its_duties_when_host_stops_during_infinite_retry_backoff()
    {
        // given: a collector wrapped in InfiniteRetryProcessor that declares its duty and then fails transiently
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        var storage = Substitute.For<IDataStorage>();
        storage
            .DeleteExpiresAsync("published", Arg.Any<DateTimeOffset>(), 1000, cancellation.Token)
            .Returns<ValueTask<int>>(_ =>
                ValueTask.FromException<int>(new InvalidOperationException("store unavailable"))
            );
        var election = new ScriptedDutyElection(CollectorProcessor.PrimaryDuty);
        var clock = new TimerSignalingFakeTimeProvider();
        await using var provider = _CreateProvider(storage, clock, election);
        await using var context = new ProcessingContext(provider, clock, cancellation.Token);
        using var sut = _CreateCollector(provider);
        var retry = new InfiniteRetryProcessor(sut, LoggerFactory);

        // when: InfiniteRetryProcessor enters its backoff wait and the host stops before the wait elapses
        var running = retry.ProcessAsync(context);
        _ = await clock.WaitForTimerAsync(AbortToken);
        election.Declared.Should().ContainSingle();

        await cancellation.CancelAsync();
        await running.Bounded();

        // then: the collector withdrew its duties even though ProcessAsync was never re-entered
        election.Declared.Should().BeEmpty();
    }

    [Fact]
    public async Task should_withdraw_its_duties_when_host_stops_between_passes()
    {
        // given: a collector that completed one pass and declared its duty
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        var storage = Substitute.For<IDataStorage>();
        var election = new ScriptedDutyElection(CollectorProcessor.PrimaryDuty);
        var clock = new TimerSignalingFakeTimeProvider();
        await using var provider = _CreateProvider(storage, clock, election);
        await using var context = new ProcessingContext(provider, clock, cancellation.Token);
        using var sut = _CreateCollector(provider);
        await _RunAsync(sut, context, clock);
        election.Declared.Should().ContainSingle();

        // when: the host stops after ProcessAsync returned without calling ProcessAsync again
        await cancellation.CancelAsync();

        // then: the collector withdrew its duties immediately on cancellation
        election.Declared.Should().BeEmpty();
    }

    [Fact]
    public async Task should_withdraw_its_duties_when_disposed()
    {
        // given: a collector that declared its duty without any stopping token
        var storage = Substitute.For<IDataStorage>();
        var election = new ScriptedDutyElection(CollectorProcessor.PrimaryDuty);
        var clock = new TimerSignalingFakeTimeProvider();
        await using var provider = _CreateProvider(storage, clock, election);
        await using var context = new ProcessingContext(provider, clock, CancellationToken.None);
        var sut = _CreateCollector(provider);
        await _RunAsync(sut, context, clock);
        election.Declared.Should().ContainSingle();

        // when: the collector is disposed (twice to confirm idempotency)
        sut.Dispose();
        sut.Dispose();

        // then: duties are withdrawn
        election.Declared.Should().BeEmpty();
    }

    [Fact]
    public async Task should_translate_disposed_duty_during_shutdown_to_cancellation_without_logging_error()
    {
        // given: a duty whose ShouldRun sees cancellation and has already been disposed by the stop callback
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        var storage = Substitute.For<IDataStorage>();
        var duty = Substitute.For<IClusterDuty>();
        duty.ShouldRun()
            .Returns(_ =>
            {
                cancellation.Cancel();
                throw new ObjectDisposedException("ElectedDuty");
            });
        var election = Substitute.For<IClusterDutyElection>();
        election.Declare(Arg.Any<string>(), Arg.Any<TimeSpan>()).Returns(duty);
        var clock = new TimerSignalingFakeTimeProvider();
        await using var provider = _CreateProvider(storage, clock, election);
        await using var context = new ProcessingContext(provider, clock, cancellation.Token);
        using var sut = _CreateCollector(provider);

        // when
        var act = () => sut.ProcessAsync(context);

        // then: treated as clean shutdown cancellation, not ObjectDisposedException
        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task should_cap_primary_collection_rounds_at_cleanup_max_batches_per_run()
    {
        // given — storage keeps returning full batches indefinitely
        var storage = Substitute.For<IDataStorage>();
        storage.DeleteExpiresAsync("published", Arg.Any<DateTimeOffset>(), 1000, AbortToken).Returns(1000);
        storage.DeleteExpiresAsync("received", Arg.Any<DateTimeOffset>(), 1000, AbortToken).Returns(0);
        storage.DeleteExpiredInboxAuditsAsync(Arg.Any<InboxHistoryRetentionCutoffs>(), 1000, AbortToken).Returns(0);
        storage.DeleteExpiredInboxReceiptsAsync(Arg.Any<InboxHistoryRetentionCutoffs>(), 1000, AbortToken).Returns(0);
        var clock = new TimerSignalingFakeTimeProvider();
        var waits = new List<TimeSpan>();
        await using var provider = _CreateProvider(storage, clock);
        await using var context = new ProcessingContext(provider, clock, AbortToken);
        using var sut = new CollectorProcessor(
            NullLogger<CollectorProcessor>.Instance,
            Options.Create(
                new MessagingOptions { CleanupInterval = TimeSpan.FromSeconds(37), CleanupMaxBatchesPerRun = 3 }
            ),
            provider
        );

        // when
        await _RunAsync(sut, context, clock, waits);

        // then — stops after exactly 3 rounds instead of draining unboundedly
        await storage.Received(3).DeleteExpiresAsync("published", Arg.Any<DateTimeOffset>(), 1000, AbortToken);
        await storage.Received(3).DeleteExpiresAsync("received", Arg.Any<DateTimeOffset>(), 1000, AbortToken);
        waits
            .Should()
            .Equal(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(37));
    }

    [Fact]
    public async Task should_cap_additional_outbox_collection_rounds_at_cleanup_max_batches_per_run()
    {
        // given — secondary outbox keeps returning full batches indefinitely
        var primary = AdditionalOutboxDoubles.CreateRelationalStorage("orders");
        var billing = AdditionalOutboxDoubles.CreateOutbox("billing");
        billing
            .Storage.DeleteExpiresAsync("billing.published", Arg.Any<DateTimeOffset>(), 1000, AbortToken)
            .Returns(1000);
        var clock = new TimerSignalingFakeTimeProvider();
        await using var provider = _CreateProvider(
            primary,
            clock,
            new LocalClusterDutyElection(),
            AdditionalOutboxDoubles.CreateOutboxes(primary, billing)
        );
        await using var context = new ProcessingContext(provider, clock, AbortToken);
        using var sut = new CollectorProcessor(
            NullLogger<CollectorProcessor>.Instance,
            Options.Create(
                new MessagingOptions { CleanupInterval = TimeSpan.FromSeconds(37), CleanupMaxBatchesPerRun = 2 }
            ),
            provider
        );

        // when
        await _RunAsync(sut, context, clock);

        // then
        await billing
            .Storage.Received(2)
            .DeleteExpiresAsync("billing.published", Arg.Any<DateTimeOffset>(), 1000, AbortToken);
    }

    [Fact]
    public async Task should_record_retention_deleted_metrics_with_fixed_snake_case_categories_only()
    {
        // given
        var primary = AdditionalOutboxDoubles.CreateRelationalStorage("orders");
        primary.DeleteExpiresAsync("published", Arg.Any<DateTimeOffset>(), 1000, AbortToken).Returns(10, 0);
        primary.DeleteExpiresAsync("received", Arg.Any<DateTimeOffset>(), 1000, AbortToken).Returns(7, 0);
        primary.DeleteExpiredInboxAuditsAsync(Arg.Any<InboxHistoryRetentionCutoffs>(), 1000, AbortToken).Returns(5, 0);
        primary
            .DeleteExpiredInboxReceiptsAsync(Arg.Any<InboxHistoryRetentionCutoffs>(), 1000, AbortToken)
            .Returns(3, 0);
        var billing = AdditionalOutboxDoubles.CreateOutbox("billing");
        billing
            .Storage.DeleteExpiresAsync("billing.published", Arg.Any<DateTimeOffset>(), 1000, AbortToken)
            .Returns(4, 0);

        var clock = new TimerSignalingFakeTimeProvider();
        await using var provider = _CreateProvider(
            primary,
            clock,
            new LocalClusterDutyElection(),
            AdditionalOutboxDoubles.CreateOutboxes(primary, billing),
            addMetrics: true
        );

        var meterFactory = provider.GetRequiredService<IMeterFactory>();
        var measurements = new ConcurrentQueue<(long Value, string? Category)>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (
                ReferenceEquals(instrument.Meter.Scope, meterFactory)
                && string.Equals(instrument.Name, MessagingMetrics.RetentionDeletedName, StringComparison.Ordinal)
            )
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>(
            (_, value, tags, _) =>
            {
                string? category = null;
                foreach (var tag in tags)
                {
                    if (string.Equals(tag.Key, MessagingMetrics.TagRetentionCategory, StringComparison.Ordinal))
                    {
                        category = tag.Value as string;
                    }
                }

                measurements.Enqueue((value, category));
            }
        );
        listener.Start();

        await using var context = new ProcessingContext(provider, clock, AbortToken);

        // when
        using var sut = _CreateCollector(provider);
        await _RunAsync(sut, context, clock);

        // then — secondary outbox reports "published" (never its outbox name "billing")
        measurements
            .Should()
            .BeEquivalentTo([
                (4L, MessagingMetrics.RetentionCategoryPublished),
                (10L, MessagingMetrics.RetentionCategoryPublished),
                (7L, MessagingMetrics.RetentionCategoryReceived),
                (5L, MessagingMetrics.RetentionCategoryInboxAudits),
                (3L, MessagingMetrics.RetentionCategoryInboxReceipts),
            ]);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(20, true)]
    [InlineData(1_000, true)]
    [InlineData(1_001, false)]
    public void should_validate_cleanup_max_batches_per_run_bounds(int value, bool expectedValid)
    {
        var validator = new MessagingOptionsValidator();
        var options = new MessagingOptions { CleanupMaxBatchesPerRun = value };

        validator.Validate(options).IsValid.Should().Be(expectedValid);
    }

    [Fact]
    public async Task should_keep_cleaning_other_outboxes_and_primary_when_one_outbox_throws_non_stopping_task_canceled_exception()
    {
        // given: one secondary outbox times out with TaskCanceledException while the host is still running
        var storage = AdditionalOutboxDoubles.CreateRelationalStorage("orders");
        var broken = AdditionalOutboxDoubles.CreateOutbox("broken");
        var timeout = new TaskCanceledException("outbox request timed out");
        broken
            .Storage.DeleteExpiresAsync("broken.published", Arg.Any<DateTimeOffset>(), 1000, AbortToken)
            .Returns<ValueTask<int>>(_ => ValueTask.FromException<int>(timeout));
        var billing = AdditionalOutboxDoubles.CreateOutbox("billing");
        var logger = Substitute.For<ILogger<CollectorProcessor>>();
        logger.IsEnabled(Arg.Any<LogLevel>()).Returns(true);
        var clock = new TimerSignalingFakeTimeProvider();
        await using var provider = _CreateProvider(
            storage,
            clock,
            new LocalClusterDutyElection(),
            AdditionalOutboxDoubles.CreateOutboxes(storage, broken, billing)
        );
        await using var context = new ProcessingContext(provider, clock, AbortToken);
        using var sut = new CollectorProcessor(
            logger,
            Options.Create(new MessagingOptions { CleanupInterval = TimeSpan.FromSeconds(37) }),
            provider
        );

        // when
        await _RunAsync(sut, context, clock);

        // then: the next outbox and primary storage still ran, and one error entry was logged for the timed-out outbox
        await billing
            .Storage.Received(1)
            .DeleteExpiresAsync("billing.published", Arg.Any<DateTimeOffset>(), 1000, AbortToken);
        await storage.Received(1).DeleteExpiresAsync("published", Arg.Any<DateTimeOffset>(), 1000, AbortToken);
        var error = logger
            .ReceivedCalls()
            .Single(call =>
                string.Equals(call.GetMethodInfo().Name, "Log", StringComparison.Ordinal)
                && (LogLevel)call.GetArguments()[0]! == LogLevel.Error
            );
        error.GetArguments()[3].Should().BeSameAs(timeout);
        error.GetArguments()[2]!.ToString().Should().Contain("broken");
    }

    [Fact]
    public async Task should_not_log_error_when_primary_cleanup_is_cancelled_by_host_stop()
    {
        // given: the host stops while primary cleanup is deleting expired rows
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        var cancellationToken = cancellation.Token;
        var storage = Substitute.For<IDataStorage>();
        storage
            .DeleteExpiresAsync("published", Arg.Any<DateTimeOffset>(), 1000, cancellationToken)
            .Returns<ValueTask<int>>(async _ =>
            {
                await cancellation.CancelAsync();
                cancellationToken.ThrowIfCancellationRequested();
                return 0;
            });
        var logger = Substitute.For<ILogger<CollectorProcessor>>();
        logger.IsEnabled(Arg.Any<LogLevel>()).Returns(true);
        var clock = new TimerSignalingFakeTimeProvider();
        await using var provider = _CreateProvider(storage, clock);
        await using var context = new ProcessingContext(provider, clock, cancellationToken);
        using var sut = new CollectorProcessor(
            logger,
            Options.Create(new MessagingOptions { CleanupInterval = TimeSpan.FromSeconds(37) }),
            provider
        );

        // when
        var act = () => _RunAsync(sut, context, clock);

        // then: shutdown propagates without logging a spurious error
        await act.Should().ThrowAsync<OperationCanceledException>();
        logger
            .ReceivedCalls()
            .Should()
            .NotContain(call =>
                string.Equals(call.GetMethodInfo().Name, "Log", StringComparison.Ordinal)
                && (LogLevel)call.GetArguments()[0]! == LogLevel.Error
            );
    }

    private static ServiceProvider _CreateProvider(
        IDataStorage storage,
        TimeProvider clock,
        IClusterDutyElection? election = null,
        MessagingOutboxes? outboxes = null,
        IMessagingCapabilityModel? capabilities = null,
        bool addMetrics = false
    )
    {
        var tableNames = Substitute.For<IStorageTableNames>();
        tableNames.GetPublishedTableName().Returns("published");
        tableNames.GetReceivedTableName().Returns("received");
        var services = new ServiceCollection().AddSingleton(storage).AddSingleton(clock).AddSingleton(tableNames);

        if (addMetrics)
        {
            services.AddMetrics();
            services.AddSingleton(sp => MessagingMetrics.Create(sp.GetRequiredService<IMeterFactory>()));
        }

        if (election is not null)
        {
            services.AddSingleton(election);
        }

        if (outboxes is not null)
        {
            services.AddSingleton(outboxes);
        }

        if (capabilities is not null)
        {
            services.AddSingleton(capabilities);
        }

        return services.BuildServiceProvider();
    }

    /// <summary>A local election that throws when asked to declare one named duty.</summary>
    private sealed class FailingOutboxDutyElection(string failingDuty) : IClusterDutyElection
    {
        private readonly LocalClusterDutyElection _inner = new();

        public IClusterDuty Declare(string name, TimeSpan interval)
        {
            return string.Equals(name, failingDuty, StringComparison.Ordinal)
                ? throw new InvalidOperationException($"{name} cannot be declared.")
                : _inner.Declare(name, interval);
        }
    }

    /// <summary>An election that runs exactly the named duties on this host and counts their progress.</summary>
    private sealed class ScriptedDutyElection(params string[] held) : IClusterDutyElection
    {
        private readonly Lock _gate = new();
        private readonly HashSet<string> _declared = [with(StringComparer.Ordinal)];
        private readonly Dictionary<string, int> _progress = [with(StringComparer.Ordinal)];

        public IReadOnlyList<string> Declared
        {
            get
            {
                lock (_gate)
                {
                    return [.. _declared];
                }
            }
        }

        public int ProgressOf(string duty)
        {
            lock (_gate)
            {
                return _progress.GetValueOrDefault(duty);
            }
        }

        private bool _Holds(string name)
        {
            return held.Contains(name, StringComparer.Ordinal);
        }

        public IClusterDuty Declare(string name, TimeSpan interval)
        {
            lock (_gate)
            {
                if (!_declared.Add(name))
                {
                    throw new InvalidOperationException($"{name} is already declared.");
                }
            }

            return new Duty(this, name);
        }

        private sealed class Duty(ScriptedDutyElection election, string name) : IClusterDuty
        {
            public string Name => name;

            public bool ShouldRun()
            {
                return election._Holds(name);
            }

            public void RecordProgress()
            {
                lock (election._gate)
                {
                    election._progress[name] = election._progress.GetValueOrDefault(name) + 1;
                }
            }

            public void Dispose()
            {
                lock (election._gate)
                {
                    election._declared.Remove(name);
                }
            }
        }
    }

    private static CollectorProcessor _CreateCollector(IServiceProvider provider) =>
        new(
            NullLogger<CollectorProcessor>.Instance,
            Options.Create(new MessagingOptions { CleanupInterval = TimeSpan.FromSeconds(37) }),
            provider
        );

    /// <summary>Runs <paramref name="processor"/> to its end, moving the clock past each wait once it is armed.</summary>
    private static async Task _RunAsync(
        IProcessor processor,
        ProcessingContext context,
        TimerSignalingFakeTimeProvider clock,
        List<TimeSpan>? waits = null
    )
    {
        var armed = clock.TimersCreated;
        var run = processor.ProcessAsync(context);

        while (await Task.WhenAny(run, clock.WhenTimersCreated(++armed)).Bounded() != run)
        {
            var wait = await clock.WaitForTimerAsync(AbortToken);
            waits?.Add(wait);
            clock.Advance(wait);
        }

        await run;
    }
}
