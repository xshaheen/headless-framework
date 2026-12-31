// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics.Metrics;
using Headless.Messaging;
using Headless.Messaging.Internal;
using Headless.Messaging.Persistence;
using Headless.Messaging.Processor;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace Tests.Processor;

public sealed class BacklogSamplingProcessorTests : TestBase
{
    private static readonly TimeSpan _Interval = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task should_report_no_measurement_when_no_sample_has_been_taken()
    {
        // given
        await using var host = _CreateInMemoryHost();
        await host.Storage.StoreMessageAsync("backlog.unsampled", _CreateMessage(), cancellationToken: AbortToken);

        // when
        using var sampler = host.CreateSampler();

        // then
        sampler.Measurements.Should().BeEmpty();
    }

    [Fact]
    public async Task should_measure_pending_count_and_oldest_age_per_table_when_a_sample_is_taken()
    {
        // given: one published row stored three minutes ago and one received row stored one minute ago
        await using var host = _CreateInMemoryHost();
        await host.Storage.StoreMessageAsync("backlog.published", _CreateMessage(), cancellationToken: AbortToken);
        host.Clock.Advance(TimeSpan.FromMinutes(2));
        await host.Storage.StoreReceivedMessageAsync("backlog.received", "backlog-group", _CreateMessage(), AbortToken);
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        using var sampler = host.CreateSampler();

        // when
        await sampler.SampleAsync(AbortToken);

        // then: each table reports its count and the wait of its oldest row, tagged by direction only
        sampler
            .Measurements.Select(m => (m.Pending, m.OldestAgeSeconds, Tags: _TagText(m.Tags)))
            .Should()
            .Equal(
                (1L, 180d, $"{MessagingMetrics.TagPersistenceType}={MessagingMetrics.PersistenceTypePublish}"),
                (1L, 60d, $"{MessagingMetrics.TagPersistenceType}={MessagingMetrics.PersistenceTypeConsume}")
            );
    }

    [Fact]
    public async Task should_measure_zero_age_when_no_row_is_waiting()
    {
        // given
        await using var host = _CreateInMemoryHost();
        using var sampler = host.CreateSampler();

        // when
        await sampler.SampleAsync(AbortToken);

        // then
        sampler.Measurements.Select(m => (m.Pending, m.OldestAgeSeconds)).Should().Equal((0L, 0d), (0L, 0d));
    }

    [Fact]
    public async Task should_observe_only_the_last_sample_of_each_host_with_identical_storage_tags()
    {
        await using var first = _CreateInMemoryHost();
        await using var second = _CreateInMemoryHost();
        using var firstSampler = first.CreateSampler();
        using var secondSampler = second.CreateSampler();
        using var firstRecorder = first.RecordMetrics();
        using var secondRecorder = second.RecordMetrics();

        await first.Storage.StoreMessageAsync("backlog.test", _CreateMessage(), cancellationToken: AbortToken);
        first.Clock.Advance(TimeSpan.FromMinutes(1));
        await firstSampler.SampleAsync(AbortToken);
        await secondSampler.SampleAsync(AbortToken);

        firstRecorder.Observe();
        secondRecorder.Observe();

        firstRecorder.Of(MessagingMetrics.BacklogPendingName).Select(m => m.Value).Should().Equal(1, 0);
        firstRecorder.Of(MessagingMetrics.BacklogOldestAgeName).Select(m => m.Value).Should().Equal(60, 0);
        secondRecorder.Of(MessagingMetrics.BacklogPendingName).Select(m => m.Value).Should().Equal(0, 0);
        secondRecorder.Of(MessagingMetrics.BacklogOldestAgeName).Select(m => m.Value).Should().Equal(0, 0);

        // A collection reads the previous sample until the next storage read.
        await first.Storage.StoreMessageAsync("backlog.test", _CreateMessage(), cancellationToken: AbortToken);
        firstRecorder.Clear();
        firstRecorder.Observe();
        firstRecorder.Of(MessagingMetrics.BacklogPendingName).Select(m => m.Value).Should().Equal(1, 0);
        await firstSampler.SampleAsync(AbortToken);
        firstRecorder.Clear();
        firstRecorder.Observe();
        firstRecorder.Of(MessagingMetrics.BacklogPendingName).Select(m => m.Value).Should().Equal(2, 0);
    }

    [Fact]
    public async Task should_take_the_first_sample_one_interval_after_processing_starts()
    {
        // given
        var monitoring = Substitute.For<IMonitoringApi>();
        monitoring.GetBacklogAsync(Arg.Any<CancellationToken>()).Returns(_Backlog(published: 4));
        var clock = new FakeTimeProvider();
        using var sampler = _CreateSampler(monitoring);
        await using var context = new ProcessingContext(_EmptyProvider(), clock, AbortToken);

        // when: the tick starts, then the clock reaches the interval
        var tick = sampler.ProcessAsync(context);
        await monitoring.DidNotReceive().GetBacklogAsync(Arg.Any<CancellationToken>());
        clock.Advance(_Interval);
        await tick.Bounded();

        // then
        await monitoring.Received(1).GetBacklogAsync(Arg.Any<CancellationToken>());
        sampler.Measurements.Select(m => m.Pending).Should().Equal(4, 0);
    }

    [Fact]
    public async Task should_keep_the_last_sample_when_a_read_fails()
    {
        // given: the first read succeeds and the next one fails
        var monitoring = Substitute.For<IMonitoringApi>();
        monitoring
            .GetBacklogAsync(Arg.Any<CancellationToken>())
            .Returns(
                _ => _Backlog(published: 3, publishedAge: TimeSpan.FromSeconds(42)),
                _ => throw new InvalidOperationException("storage unreachable")
            );
        using var sampler = _CreateSampler(monitoring);
        await sampler.SampleAsync(AbortToken);
        var first = sampler.Measurements.ToArray();

        // when
        var act = () => sampler.SampleAsync(AbortToken);

        // then: the failure is absorbed and the gauges keep the earlier reading
        await act.Should().NotThrowAsync();
        sampler.Measurements.Should().Equal(first);
        sampler.Measurements[0].Pending.Should().Be(3);
        sampler.Measurements[0].OldestAgeSeconds.Should().Be(42);
    }

    [Fact]
    public async Task should_report_parked_keys_per_consumer_until_a_consumer_has_none()
    {
        // given: two consumers with parked keys, then only one, then a read that fails
        var meters = new ServiceCollection().AddMetrics().BuildServiceProvider();
        await using var _ = meters;
        var factory = meters.GetRequiredService<IMeterFactory>();
        using var recorder = TelemetryRecorder.ForMeterFactory(factory, MessagingDiagnostics.SourceName);
        var monitoring = Substitute.For<IMonitoringApi>();
        monitoring
            .GetBacklogAsync(Arg.Any<CancellationToken>())
            .Returns(
                _ => _ParkedBacklog(_Parked("orders", keys: 2, messages: 3), _Parked("payments", keys: 1, messages: 4)),
                _ => _ParkedBacklog(_Parked("payments", keys: 1, messages: 5)),
                _ => throw new InvalidOperationException("storage unreachable")
            );
        using var sampler = _CreateSampler(monitoring, MessagingMetrics.Create(factory));

        // when / then: each consumer reports its parked keys and the messages behind them
        await sampler.SampleAsync(AbortToken);
        _ObserveParked(recorder).Should().BeEquivalentTo([("orders", 2d, 3d), ("payments", 1d, 4d)]);

        // when / then: the released consumer reports zero instead of vanishing
        await sampler.SampleAsync(AbortToken);
        _ObserveParked(recorder).Should().BeEquivalentTo([("orders", 0d, 0d), ("payments", 1d, 5d)]);

        // when / then: a failed read keeps the last sample
        await sampler.SampleAsync(AbortToken);
        _ObserveParked(recorder).Should().BeEquivalentTo([("orders", 0d, 0d), ("payments", 1d, 5d)]);
    }

    [Fact]
    public async Task should_propagate_cancellation_when_the_sample_is_canceled()
    {
        // given
        using var cancellation = new CancellationTokenSource();
        var monitoring = Substitute.For<IMonitoringApi>();
        monitoring
            .GetBacklogAsync(Arg.Any<CancellationToken>())
            .Returns<ValueTask<BacklogView>>(call =>
            {
                cancellation.Cancel();
                throw new OperationCanceledException(call.Arg<CancellationToken>());
            });
        using var sampler = _CreateSampler(monitoring);

        // when
        var act = () => sampler.SampleAsync(cancellation.Token);

        // then
        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task should_report_nothing_on_the_gauges_when_the_sampler_is_disposed()
    {
        // given
        await using var host = _CreateInMemoryHost();
        using var recorder = host.RecordMetrics();
        using (var sampler = host.CreateSampler())
        {
            await sampler.SampleAsync(AbortToken);
            recorder.Observe();
            recorder.Of(MessagingMetrics.BacklogPendingName).Should().HaveCount(2);
        }

        recorder.Clear();
        recorder.Observe();
        recorder.Of(MessagingMetrics.BacklogPendingName).Should().BeEmpty();
        recorder.Of(MessagingMetrics.BacklogOldestAgeName).Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_run_the_sampler_only_when_an_interval_is_set(bool enabled)
    {
        // given: a sampler registration that records whether the processing server asked for it
        var resolved = false;
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(new FakeTimeProvider());
        services.AddSingleton(sp =>
        {
            resolved = true;
            return ActivatorUtilities.CreateInstance<BacklogSamplingProcessor>(sp);
        });
        services.AddHeadlessMessaging(setup =>
        {
            setup.Options.BacklogSamplingInterval = enabled ? _Interval : null;
            setup.UseInMemory();
            setup.UseProcessLocalInMemoryStorage();
        });
        await using var provider = services.BuildServiceProvider();
        var server = provider.GetServices<IProcessingServer>().OfType<MessageProcessingServer>().Single();

        // when
        await server.StartAsync(AbortToken);
        await ((IProcessingServerShutdown)server).StopAsync(TimeSpan.FromSeconds(5));

        // then
        resolved.Should().Be(enabled);
    }

    private static InMemoryHost _CreateInMemoryHost()
    {
        var clock = new FakeTimeProvider();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(clock);
        services.AddHeadlessMessaging(setup =>
        {
            setup.Options.BacklogSamplingInterval = _Interval;
            setup.UseInMemory();
            setup.UseProcessLocalInMemoryStorage();
        });

        return new InMemoryHost(services.BuildServiceProvider(), clock);
    }

    private static BacklogSamplingProcessor _CreateSampler(IMonitoringApi monitoring, MessagingMetrics? metrics = null)
    {
        var storage = Substitute.For<IDataStorage>();
        storage.GetMonitoringApi().Returns(monitoring);
        var services = new ServiceCollection();
        services.AddSingleton(storage);

        if (metrics is not null)
        {
            services.AddSingleton(metrics);
        }

        return new BacklogSamplingProcessor(
            NullLogger<BacklogSamplingProcessor>.Instance,
            Options.Create(new MessagingOptions { BacklogSamplingInterval = _Interval }),
            services.BuildServiceProvider()
        );
    }

    private static string _TagText(KeyValuePair<string, object?>[] tags) =>
        string.Join(',', tags.Select(tag => $"{tag.Key}={tag.Value}"));

    private static IServiceProvider _EmptyProvider() => new ServiceCollection().BuildServiceProvider();

    private static ValueTask<BacklogView> _Backlog(long published, TimeSpan? publishedAge = null)
    {
        return ValueTask.FromResult(
            new BacklogView
            {
                PublishedPending = published,
                ReceivedPending = 0,
                OldestPublishedPendingAge = publishedAge,
            }
        );
    }

    private static ParkedKeyBacklog _Parked(string consumer, long keys, long messages) =>
        new()
        {
            ConsumerIdentity = consumer,
            Keys = keys,
            Messages = messages,
        };

    private static ValueTask<BacklogView> _ParkedBacklog(params ParkedKeyBacklog[] parked) =>
        ValueTask.FromResult(
            new BacklogView
            {
                PublishedPending = 0,
                ReceivedPending = 0,
                ParkedKeys = parked,
            }
        );

    private static List<(string Consumer, double Keys, double Messages)> _ObserveParked(TelemetryRecorder recorder)
    {
        recorder.Clear();
        recorder.Observe();
        var messages = read(MessagingMetrics.SequentialParkedMessagesName);
        return
        [
            .. read(MessagingMetrics.SequentialParkedKeysName)
                .Select(keys => (keys.Key, keys.Value, messages[keys.Key])),
        ];

        Dictionary<string, double> read(string instrument) =>
            recorder
                .Of(instrument)
                .ToDictionary(
                    static m => (string)m.Tags[MessagingMetrics.TagConsumerGroupName]!,
                    static m => m.Value,
                    StringComparer.Ordinal
                );
    }

    private static Message _CreateMessage()
    {
        return new Message(
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                [Headers.MessageId] = Guid.NewGuid().ToString(),
                [Headers.MessageName] = "backlog.test",
            },
            "{}"
        );
    }

    private sealed class InMemoryHost(ServiceProvider provider, FakeTimeProvider clock) : IAsyncDisposable
    {
        public FakeTimeProvider Clock { get; } = clock;

        public IDataStorage Storage { get; } = provider.GetRequiredService<IDataStorage>();

        public TelemetryRecorder RecordMetrics() =>
            TelemetryRecorder.ForMeterFactory(
                provider.GetRequiredService<IMeterFactory>(),
                MessagingDiagnostics.SourceName
            );

        public BacklogSamplingProcessor CreateSampler() =>
            ActivatorUtilities.CreateInstance<BacklogSamplingProcessor>(provider);

        public ValueTask DisposeAsync() => provider.DisposeAsync();
    }
}
