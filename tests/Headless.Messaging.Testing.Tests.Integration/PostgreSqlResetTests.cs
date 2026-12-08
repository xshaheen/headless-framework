// Copyright (c) Mahmoud Shaheen. All rights reserved.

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
/// Proves that <see cref="MessagingTestHarness.ResetAsync"/> waits for in-flight work on relational storage, as it
/// does on in-memory storage, so a shared host on the application's database resets without clearing observations
/// under a consumer that is still running.
/// </summary>
[Collection<PostgreSqlHarnessFixture>]
public sealed class PostgreSqlResetTests(PostgreSqlHarnessFixture fixture) : TestBase
{
    private const string _MessageName = "tests.messaging-testing.gated-event";

    [Fact]
    public async Task should_wait_for_a_running_consumer_before_reset_returns_on_postgresql_storage()
    {
        // given
        await using var provider = await _StartHostAsync("reset_waits");
        var harness = provider.GetRequiredService<MessagingTestHarness>();
        var consumer = provider.GetRequiredService<GatedConsumer>();

        await harness.Publisher.PublishAsync(new GatedEvent("G1"), cancellationToken: AbortToken);
        await consumer.Started.WaitAsync(TimeSpan.FromSeconds(10), AbortToken);

        // when: the consumer is mid-execution, so its received row is still Scheduled
        var reset = harness.ResetAsync(cancellationToken: AbortToken);
        var returnedBeforeRelease = reset.IsCompleted;

        consumer.Release();
        await reset;

        // then: the consumer finished, its row settled before the reset returned, and its Consumed observation was
        // cleared by the reset rather than recorded after it
        returnedBeforeRelease.Should().BeFalse("the reset must wait while a consumer is still running");
        consumer.Finished.Should().BeTrue();
        harness.Consumed.Should().BeEmpty();
        harness.Published.Should().BeEmpty();

        var monitoring = provider.GetRequiredService<IDataStorage>().GetMonitoringApi();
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
        await using var provider = await _StartHostAsync("reset_timeout");
        var harness = provider.GetRequiredService<MessagingTestHarness>();
        var consumer = provider.GetRequiredService<GatedConsumer>();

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
    public async Task should_not_wait_for_a_delayed_publish_that_is_not_yet_due_on_postgresql_storage()
    {
        // given: a delay under one minute is stored Queued and parked until due, so no thread works on it yet
        await using var provider = await _StartHostAsync("reset_parked");
        var harness = provider.GetRequiredService<MessagingTestHarness>();
        var monitoring = provider.GetRequiredService<IDataStorage>().GetMonitoringApi();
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

    private async Task<ServiceProvider> _StartHostAsync(string databaseSuffix)
    {
        var database = fixture.DerivedDatabaseName(databaseSuffix);
        await fixture.CreateDatabaseAsync(database, AbortToken);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<GatedConsumer>();
        services.AddHeadlessMessaging(setup =>
        {
            setup.UseInMemory();
            setup.UsePostgreSql(fixture.ConnectionStringFor(database));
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

        return provider;
    }
}
