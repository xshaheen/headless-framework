// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless.Hosting;
using Headless.Messaging;
using Headless.Messaging.Persistence;
using Headless.Messaging.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

public sealed record GatedEvent(string Id);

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

    public async ValueTask ConsumeAsync(ConsumeContext<GatedEvent> context, CancellationToken cancellationToken)
    {
        _started.TrySetResult();
        await _gate.Task.WaitAsync(cancellationToken);
        Finished = true;
    }
}

public sealed class GatedModule : IMessagingModule
{
    // The registered singleton is resolved before one is built, so the test drives the instance it holds.
    public static void Register(MessagingCatalogBuilder catalog) =>
        catalog.AddBusConsumer<GatedConsumer, GatedEvent>(
            "tests.messaging-testing.gated",
            everyInstance: false,
            static (services, context, cancellationToken) =>
                ActivatorUtilities
                    .GetServiceOrCreateInstance<GatedConsumer>(services)
                    .ConsumeAsync((ConsumeContext<GatedEvent>)context, cancellationToken)
        );
}

/// <summary>
/// Proves that <see cref="MessagingTestHarness.ResetAsync"/> waits for in-flight work on a relational storage, as it
/// does on in-memory storage, so a shared host on the application's database resets without clearing observations
/// under a consumer that is still running. Each engine runs the same tests through its own derived class.
/// </summary>
public abstract class RelationalResetTestsBase : TestBase
{
    private const string _MessageName = "tests.messaging-testing.gated-event";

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

        await harness.Publisher.PublishAsync(new GatedEvent("G1"), cancellationToken: AbortToken);
        await consumer.Started.WaitAsync(TimeSpan.FromSeconds(10), AbortToken);

        // when: the consumer is mid-execution, so its received row is still Scheduled; whether the reset holds while
        // it runs is proven by the timeout test below, which needs no real wait to show it
        var reset = harness.ResetAsync(cancellationToken: AbortToken);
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

        await harness.Publisher.PublishAsync(new GatedEvent("G2"), cancellationToken: AbortToken);
        await consumer.Started.WaitAsync(TimeSpan.FromSeconds(10), AbortToken);

        try
        {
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

        await harness.Publisher.PublishAsync(new GatedEvent("G4"), cancellationToken: AbortToken);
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

    private async Task<HarnessHost> _StartHostAsync(string databaseSuffix)
    {
        var connectionString = await CreateDatabaseAsync(databaseSuffix);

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
            messaging.Message<GatedEvent>(_MessageName);
            messaging.AddModule<GatedModule>();
        });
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
