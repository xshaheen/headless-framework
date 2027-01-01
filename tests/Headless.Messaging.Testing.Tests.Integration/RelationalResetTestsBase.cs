// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless.Hosting;
using Headless.Messaging;
using Headless.Messaging.Persistence;
using Headless.Messaging.Testing;
using Headless.Primitives;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

public sealed record GatedEvent(string Id)
{
    public static readonly SignalTopic<GatedEvent> Topic = new("tests.messaging-testing.gated-event");
}

/// <summary>Holds a consumption open until the test releases it, so a test can race a reset against in-flight work.</summary>
public sealed class GatedConsumer : IConsume<GatedEvent>
{
    private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task Started => _started.Task;

    public bool Finished { get; private set; }

    public void Release()
    {
        _gate.TrySetResult();
    }

    public async ValueTask<Result> ConsumeAsync(ConsumeContext<GatedEvent> context, CancellationToken cancellationToken)
    {
        _started.TrySetResult();
        await _gate.Task.WaitAsync(cancellationToken);
        Finished = true;

        return Result.Success;
    }
}

public sealed class GatedModule : IMessagingModule
{
    // The registered singleton is resolved before one is built, so the test drives the instance it holds.
    public static void Register(MessagingCatalogBuilder catalog)
    {
        catalog.AddTopic(GatedEvent.Topic);

        catalog.AddBusConsumer<GatedConsumer, GatedEvent>(
            "tests.messaging-testing.gated",
            everyInstance: false,
            static (services, context, cancellationToken) =>
                ActivatorUtilities
                    .GetServiceOrCreateInstance<GatedConsumer>(services)
                    .ConsumeAsync((ConsumeContext<GatedEvent>)context, cancellationToken)
        );
    }
}

/// <summary>
/// Proves that <see cref="MessagingTestHarness.ResetAsync(MessagingHarnessResetOptions, CancellationToken)"/> waits for in-flight work on a relational storage, as it
/// does on in-memory storage, so a shared host on the application's database resets without clearing observations
/// under a consumer that is still running. Each engine runs the same tests through its own derived class.
/// </summary>
public abstract partial class RelationalResetTestsBase : TestBase
{
    private const string _MessageName = "tests.messaging-testing.gated-event";
    private const string _AbandonedName = "orders.placed";

    // An upper bound for a reset expected to succeed, not a wait: SQL Server under parallel suites has taken over five
    // seconds to commit a consumer's inbox transaction, the harness's default timeout.
    private static readonly TimeSpan _LoadedDatabaseBound = TimeSpan.FromSeconds(30);

    private static readonly MessageListQuery _ScheduledReceives = new()
    {
        MessageType = MessageType.Subscribe,
        Status = StatusName.Scheduled,
    };

    /// <summary>Creates a database of the test's own and returns its connection string.</summary>
    protected abstract Task<string> CreateDatabaseAsync(string suffix);

    /// <summary>Registers the engine's messaging storage on <paramref name="connectionString"/>.</summary>
    protected abstract void UseStorage(MessagingSetupBuilder setup, string connectionString);

    /// <summary>Creates an unopened connection to <paramref name="connectionString"/>.</summary>
    protected abstract DbConnection CreateConnection(string connectionString);

    /// <summary>Returns the engine's quoted name of the storage column <paramref name="pascalName"/>.</summary>
    protected abstract string ColumnName(string pascalName);

    [Fact]
    public async Task should_wait_for_a_running_consumer_before_reset_returns()
    {
        // given
        await using var host = await _StartHostAsync("reset_waits");
        var harness = host.Provider.GetRequiredService<MessagingTestHarness>();
        var consumer = host.Provider.GetRequiredService<GatedConsumer>();

        await harness.Publisher.PublishAsync(GatedEvent.Topic, new GatedEvent("G1"), cancellationToken: AbortToken);
        await consumer.Started.WaitAsync(TimeSpan.FromSeconds(10), AbortToken);

        // when: the consumer is mid-execution, so its received row is still Scheduled; whether the reset holds while
        // it runs is proven by the timeout test below, which needs no real wait to show it
        var reset = harness.ResetAsync(_LoadedDatabaseBound, AbortToken);
        consumer.Release();
        await reset;

        // then: the consumer finished, its row settled before the reset returned, and its Consumed observation was
        // cleared by the reset rather than recorded after it
        consumer.Finished.Should().BeTrue();
        harness.Consumed.Should().BeEmpty();
        harness.Published.Should().BeEmpty();

        var monitoring = host.Provider.GetRequiredService<IDataStorage>().GetMonitoringApi();
        var succeeded = await monitoring.CountMessagesAsync(
            new MessageListQuery { MessageType = MessageType.Subscribe, Status = StatusName.Succeeded },
            cancellationToken: AbortToken
        );
        succeeded.Count.Should().Be(1);
    }

    [Fact]
    public async Task should_throw_timeout_naming_the_message_when_in_flight_work_outlives_the_timeout()
    {
        // given
        await using var host = await _StartHostAsync("reset_timeout");
        var harness = host.Provider.GetRequiredService<MessagingTestHarness>();
        var consumer = host.Provider.GetRequiredService<GatedConsumer>();

        await harness.Publisher.PublishAsync(GatedEvent.Topic, new GatedEvent("G2"), cancellationToken: AbortToken);
        await consumer.Started.WaitAsync(TimeSpan.FromSeconds(10), AbortToken);

        try
        {
            // The publish has settled, so no open transaction holds a row the reset has to name.
            await harness.WaitForOutboxStatusAsync<GatedEvent>(StatusName.Succeeded, _LoadedDatabaseBound, AbortToken);

            // when
            var act = () => harness.ResetAsync(TimeSpan.FromMilliseconds(300), AbortToken);

            // then
            var thrown = await act.Should().ThrowAsync<TimeoutException>();
            thrown.Which.Message.Should().Contain("never settled").And.Contain(_MessageName);
        }
        finally
        {
            consumer.Release();
        }
    }

    [Fact]
    public async Task should_treat_a_row_an_open_transaction_holds_as_in_flight()
    {
        // given: a consumer is running, so its received row is Scheduled, and its publish has settled
        await using var host = await _StartHostAsync("reset_locked");
        var harness = host.Provider.GetRequiredService<MessagingTestHarness>();
        var consumer = host.Provider.GetRequiredService<GatedConsumer>();
        var monitoring = host.Provider.GetRequiredService<IDataStorage>().GetMonitoringApi();
        var tables = host.Provider.GetRequiredService<IStorageTableNames>();

        await harness.Publisher.PublishAsync(GatedEvent.Topic, new GatedEvent("G4"), cancellationToken: AbortToken);
        await consumer.Started.WaitAsync(TimeSpan.FromSeconds(10), AbortToken);

        try
        {
            await harness.WaitForOutboxStatusAsync<GatedEvent>(StatusName.Succeeded, cancellationToken: AbortToken);

            var running = await monitoring.ListMessagesAsync(_ScheduledReceives, after: null, 1, AbortToken);
            var row = running.Items.Should().ContainSingle().Subject;

            // and: an open transaction moves that row out of Scheduled, as the transactional inbox's completion write
            // does between the handler's return and the commit
            await using var connection = CreateConnection(host.ConnectionString);
            await connection.OpenAsync(AbortToken);
            await using var transaction = await connection.BeginTransactionAsync(AbortToken);
            await using (var command = connection.CreateCommand())
            {
                command.Transaction = transaction;
                command.CommandText =
                    $"UPDATE {tables.GetReceivedTableName()} SET {ColumnName("StatusName")} = 'Succeeded' WHERE {ColumnName("Id")} = @id";
                var id = command.CreateParameter();
                id.ParameterName = "@id";
                id.Value = row.StorageId;
                command.Parameters.Add(id);
                (await command.ExecuteNonQueryAsync(AbortToken)).Should().Be(1);
            }

            // when
            var act = () => harness.ResetAsync(TimeSpan.FromMilliseconds(500), AbortToken);

            // then: the reset counts the row the transaction holds as in flight instead of skipping it
            await act.Should().ThrowAsync<TimeoutException>();
        }
        finally
        {
            consumer.Release();
        }
    }

    [Fact]
    public async Task should_not_wait_for_a_delayed_publish_that_is_not_yet_due()
    {
        // given: a delay under one minute is stored Queued and parked until due, so no thread works on it yet
        await using var host = await _StartHostAsync("reset_parked");
        var harness = host.Provider.GetRequiredService<MessagingTestHarness>();
        var monitoring = host.Provider.GetRequiredService<IDataStorage>().GetMonitoringApi();
        var queued = new MessageListQuery { MessageType = MessageType.Publish, Status = StatusName.Queued };

        await harness.Publisher.PublishAsync(
            GatedEvent.Topic,
            new GatedEvent("G3"),
            new PublishOptions { Delay = TimeSpan.FromSeconds(30) },
            AbortToken
        );
        (await monitoring.CountMessagesAsync(queued, cancellationToken: AbortToken)).Count.Should().Be(1);

        // when
        var act = () => harness.ResetAsync(TimeSpan.FromSeconds(2), AbortToken);

        // then: the reset does not wait for it, and the relational store keeps the parked row
        await act.Should().NotThrowAsync();
        (await monitoring.CountMessagesAsync(queued, cancellationToken: AbortToken)).Count.Should().Be(1);
    }

    [Fact]
    public async Task should_not_wait_for_a_row_another_host_stored_and_abandoned_when_scoped_to_this_host()
    {
        // given: the shared host and another host on one database; the other host stores a received row as its
        // consumer does before handing it to the dispatcher, then stops before it ever runs
        var connectionString = await CreateDatabaseAsync("reset_foreign");
        await using var host = await _StartHostOnAsync(connectionString);
        var harness = host.Provider.GetRequiredService<MessagingTestHarness>();
        var monitoring = host.Provider.GetRequiredService<IDataStorage>().GetMonitoringApi();

        await _StoreAndAbandonOnAnotherHostAsync(connectionString);
        (await monitoring.CountMessagesAsync(_ScheduledReceives, cancellationToken: AbortToken)).Count.Should().Be(1);

        // when: the default scope waits on every row in the database
        var waitOnAll = () => harness.ResetAsync(TimeSpan.FromMilliseconds(500), AbortToken);

        // then
        var thrown = await waitOnAll.Should().ThrowAsync<TimeoutException>();
        thrown.Which.Message.Should().Contain($"received '{_AbandonedName}' (Scheduled)");

        // when: the reset is scoped to this host; the timeout only bounds a loaded database's reads, because the
        // abandoned row never settles, so a reset that waited on it would still throw
        var waitOnThisHost = () =>
            harness.ResetAsync(
                new MessagingHarnessResetOptions
                {
                    Timeout = _LoadedDatabaseBound,
                    StorageWait = StorageWaitScope.ThisHost,
                },
                AbortToken
            );

        // then: it returns, and the relational store keeps the abandoned row
        await waitOnThisHost.Should().NotThrowAsync();
        (await monitoring.CountMessagesAsync(_ScheduledReceives, cancellationToken: AbortToken)).Count.Should().Be(1);
    }

    [Fact]
    public async Task should_wait_for_its_own_running_consumer_when_scoped_to_this_host()
    {
        // given: the shared host's consumer is mid-execution beside a row another host abandoned
        var connectionString = await CreateDatabaseAsync("reset_own");
        await using var host = await _StartHostOnAsync(connectionString);
        var harness = host.Provider.GetRequiredService<MessagingTestHarness>();
        var consumer = host.Provider.GetRequiredService<GatedConsumer>();

        await _StoreAndAbandonOnAnotherHostAsync(connectionString);
        await harness.Publisher.PublishAsync(GatedEvent.Topic, new GatedEvent("G5"), cancellationToken: AbortToken);
        await consumer.Started.WaitAsync(TimeSpan.FromSeconds(10), AbortToken);

        try
        {
            // The publish has settled, so no open transaction holds a row the reset has to name.
            await harness.WaitForOutboxStatusAsync<GatedEvent>(StatusName.Succeeded, _LoadedDatabaseBound, AbortToken);

            // when
            var act = () =>
                harness.ResetAsync(
                    new MessagingHarnessResetOptions
                    {
                        Timeout = TimeSpan.FromMilliseconds(500),
                        StorageWait = StorageWaitScope.ThisHost,
                    },
                    AbortToken
                );

            // then: its own running row holds the reset, named alone
            var thrown = await act.Should().ThrowAsync<TimeoutException>();
            thrown
                .Which.Message.Should()
                .Contain("never settled")
                .And.Contain(_MessageName)
                .And.NotContain(_AbandonedName);
        }
        finally
        {
            consumer.Release();
        }

        // and: once the consumer finishes, the scoped reset waits for its row to settle and clears its observations;
        // the bound covers the inbox commit on a database other suites are loading, and the reset returns once it lands
        await harness.ResetAsync(
            new MessagingHarnessResetOptions
            {
                Timeout = _LoadedDatabaseBound,
                StorageWait = StorageWaitScope.ThisHost,
            },
            AbortToken
        );
        consumer.Finished.Should().BeTrue();
        harness.Consumed.Should().BeEmpty();
    }

    [Fact]
    public async Task should_flush_local_work_without_waiting_for_a_row_another_host_abandoned()
    {
        await using var host = await _StartHostAsync("flush_foreign");
        var harness = host.Provider.GetRequiredService<MessagingTestHarness>();
        var consumer = host.Provider.GetRequiredService<GatedConsumer>();
        var monitoring = host.Provider.GetRequiredService<IDataStorage>().GetMonitoringApi();
        await _StoreAndAbandonOnAnotherHostAsync(host.ConnectionString);
        await harness.Publisher.PublishAsync(
            GatedEvent.Topic,
            new GatedEvent("flush-local"),
            cancellationToken: AbortToken
        );

        try
        {
            await consumer.Started.WaitAsync(_LoadedDatabaseBound, AbortToken);

            // The publish has settled, so no open transaction holds a row the flush has to name.
            await harness.WaitForOutboxStatusAsync<GatedEvent>(StatusName.Succeeded, _LoadedDatabaseBound, AbortToken);
            var waitOnLocalWork = () =>
                harness.FlushBatchesAsync(StorageWaitScope.ThisHost, TimeSpan.FromMilliseconds(500), AbortToken);
            var timeout = await waitOnLocalWork.Should().ThrowAsync<TimeoutException>();
            timeout.Which.Message.Should().Contain(_MessageName).And.NotContain(_AbandonedName);
        }
        finally
        {
            consumer.Release();
        }

        await harness.FlushBatchesAsync(StorageWaitScope.ThisHost, _LoadedDatabaseBound, AbortToken);

        consumer.Finished.Should().BeTrue();
        // The flush returns once storage shows the row settled, but the harness records the transition on the delivery
        // thread just after that write lands, so wait for the observation rather than reading it straight away.
        await harness.WaitForInboxCommittedAsync<GatedEvent>(
            timeout: _LoadedDatabaseBound,
            cancellationToken: AbortToken
        );
        harness.InboxTransitions.Should().ContainSingle(row => row.Status == StatusName.Succeeded);
        (await monitoring.CountMessagesAsync(_ScheduledReceives, cancellationToken: AbortToken)).Count.Should().Be(1);
    }

    [Fact]
    public async Task should_reset_through_the_provider_without_waiting_for_a_row_another_host_abandoned()
    {
        await using var host = await _StartHostAsync("provider_reset_foreign");
        var harness = host.Provider.GetRequiredService<MessagingTestHarness>();
        var consumer = host.Provider.GetRequiredService<GatedConsumer>();
        var monitoring = host.Provider.GetRequiredService<IDataStorage>().GetMonitoringApi();
        await _StoreAndAbandonOnAnotherHostAsync(host.ConnectionString);
        consumer.Release();
        await harness.Publisher.PublishAsync(
            GatedEvent.Topic,
            new GatedEvent("reset-local"),
            cancellationToken: AbortToken
        );
        await harness.WaitForInboxCommittedAsync<GatedEvent>(
            timeout: _LoadedDatabaseBound,
            cancellationToken: AbortToken
        );

        await host.Provider.ResetMessagingHarnessAsync(StorageWaitScope.ThisHost, AbortToken);

        harness.InboxTransitions.Should().BeEmpty();
        (await monitoring.CountMessagesAsync(_ScheduledReceives, cancellationToken: AbortToken)).Count.Should().Be(1);
    }

    /// <summary>
    /// Starts a second host on <paramref name="connectionString"/>, stores a received row through its storage as its
    /// consumer does before handing the row to its dispatcher, and stops the host before it hands the row over.
    /// </summary>
    private async Task _StoreAndAbandonOnAnotherHostAsync(string connectionString)
    {
        await using var other = await _StartHostOnAsync(connectionString);

        var message = new Message(
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                [Headers.MessageId] = Guid.NewGuid().ToString("N"),
                [Headers.MessageName] = _AbandonedName,
            },
            value: null
        );

        await other
            .Provider.GetRequiredService<IDataStorage>()
            .StoreReceivedMessageAsync(_AbandonedName, "another-host.orders", message, AbortToken);
    }

    private async Task<HarnessHost> _StartHostAsync(string databaseSuffix)
    {
        return await _StartHostOnAsync(await CreateDatabaseAsync(databaseSuffix));
    }

    private ServiceCollection _CreateServices(string connectionString)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<GatedConsumer>();
        services.AddHeadlessMessaging(setup =>
        {
            setup.UseInMemory();
            UseStorage(setup, connectionString);
        });
        services.ConfigureMessaging(messaging =>
        {
            messaging.Message(GatedEvent.Topic, MessageLanes.Bus);
            messaging.AddModule<GatedModule>();
        });
        return services;
    }

    private async Task<HarnessHost> _StartHostOnAsync(string connectionString)
    {
        var services = _CreateServices(connectionString);
        services.AddMessagingTestHarness();
        var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });

        // A bare provider runs no deploy step, so the storage tables are created here before messaging verifies them.
        await provider.ProvisionResourcesAsync(AbortToken);
        await provider.GetRequiredService<IBootstrapper>().BootstrapAsync(AbortToken);

        return new HarnessHost(provider, connectionString);
    }

    private sealed class HarnessHost(ServiceProvider provider, string connectionString) : IAsyncDisposable
    {
        public ServiceProvider Provider { get; } = provider;

        public string ConnectionString { get; } = connectionString;

        public ValueTask DisposeAsync() => Provider.DisposeAsync();
    }
}
