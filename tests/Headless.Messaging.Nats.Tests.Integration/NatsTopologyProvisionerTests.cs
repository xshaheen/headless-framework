// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Hosting;
using Headless.Messaging;
using Headless.Messaging.Nats;
using Headless.Messaging.Persistence;
using Headless.Primitives;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using NATS.Client.JetStream;
using Tests.Helpers;

namespace Tests;

/// <summary>
/// The JetStream streams and shared durables as a deploy-time resource: provision creates what the registered consumers
/// and Queue messages need, the host only binds and checks them, purge empties them, and delete removes the durables and keeps the streams.
/// </summary>
[Collection("Nats")]
public sealed class NatsTopologyProvisionerTests(NatsFixture fixture) : TestBase
{
    [Fact]
    public async Task should_provision_verify_purge_and_delete_the_shared_topology()
    {
        // given
        var host = _Build();
        await using var _ = host.Provider;
        var topology = (await _ResourcesAsync(host.Provider))
            .Should()
            .ContainSingle(r =>
                string.Equals(r.Kind, SetupMessagingNats.TopologyResourceKind, StringComparison.Ordinal)
            )
            .Which;
        var js = new NatsJSContext(await fixture.GetConnectionAsync());

        await FluentActions
            .Awaiting(() => topology.VerifyAsync(AbortToken))
            .Should()
            .ThrowAsync<ResourceProvisioningException>()
            .WithMessage($"*stream '{host.StreamName}' does not exist*resources provision*");

        // when
        await host.Provider.ProvisionResourcesAsync(AbortToken);

        // then
        (await _StreamExistsAsync(js, host.StreamName)).Should().BeTrue();
        (await _ConsumerExistsAsync(js, host.StreamName, host.DurableName)).Should().BeTrue();
        await topology.VerifyAsync(AbortToken);
        var status = await topology.GetStatusAsync(AbortToken);
        status.Should().Contain(new KeyValuePair<string, string>(host.StreamName, "0 messages, 1 consumers"));

        // and when - provisioning again changes nothing, and a message waits on the stream until purge empties it
        await host.Provider.ProvisionResourcesAsync(AbortToken);
        await js.PublishAsync(host.Subject, """{"Value":"first"}"""u8.ToArray(), cancellationToken: AbortToken);
        (await _StoredMessagesAsync(js, host.StreamName)).Should().Be(1);
        await host.Provider.PurgeResourcesAsync(AbortToken);

        // then
        (await _StoredMessagesAsync(js, host.StreamName)).Should().Be(0);
        (await _ConsumerExistsAsync(js, host.StreamName, host.DurableName)).Should().BeTrue();

        // and when - a message waits on the stream for a consumer that has not bound yet
        await js.PublishAsync(host.Subject, """{"Value":"second"}"""u8.ToArray(), cancellationToken: AbortToken);
        await host.Provider.DeleteResourcesAsync(AbortToken);

        // then - delete removes this host's durable and keeps the stream and the message stored on it
        (await _ConsumerExistsAsync(js, host.StreamName, host.DurableName)).Should().BeFalse();
        (await _StreamExistsAsync(js, host.StreamName)).Should().BeTrue();
        (await _StoredMessagesAsync(js, host.StreamName)).Should().Be(1);
        await FluentActions
            .Awaiting(() => topology.VerifyAsync(AbortToken))
            .Should()
            .ThrowAsync<ResourceProvisioningException>()
            .WithMessage(
                $"*durable consumer '{host.StreamName}/{host.DurableName}' does not exist*resources provision*"
            );

        // Delete keeps streams, so the test removes its own.
        (await js.DeleteStreamAsync(host.StreamName, AbortToken)).Should().BeTrue();
    }

    [Fact]
    public async Task should_create_nothing_hold_readiness_and_recover_when_the_host_starts_before_resources_provision()
    {
        // given — a reachable server without the topology is a deployment step not yet run, not an outage
        var host = _Build();
        await using var _ = host.Provider;
        var js = new NatsJSContext(await fixture.GetConnectionAsync());

        // when, then
        await StartBeforeProvisioningScenario.RunAsync(
            host.Provider,
            missing: $"*stream '{host.StreamName}' does not exist*",
            publishAsync: async cancellationToken =>
                await js.PublishAsync(
                    host.Subject,
                    """{"Value":"first"}"""u8.ToArray(),
                    cancellationToken: cancellationToken
                ),
            received: () => host.Provider.GetRequiredService<OrderConsumer>().Received.Task,
            AbortToken,
            beforeProvisioningAsync: async _ =>
                (await _StreamExistsAsync(js, host.StreamName))
                    .Should()
                    .BeFalse("the running host creates no stream or durable")
        );
    }

    [Fact]
    public async Task should_hold_the_resources_warmup_naming_the_missing_stream_until_resources_provision_runs()
    {
        // given
        var host = _Build();
        await using var _ = host.Provider;
        var warmup = host
            .Provider.GetServices<IWarmup>()
            .Should()
            .ContainSingle(w => string.Equals(w.Name, "Resources", StringComparison.Ordinal))
            .Which;

        // when
        var beforeProvision = () => warmup.WarmUpAsync(AbortToken);

        // then
        await beforeProvision
            .Should()
            .ThrowAsync<ResourceProvisioningException>()
            .WithMessage($"*stream '{host.StreamName}' does not exist*resources provision*");

        // and when - the deployment creates the topology
        await host.Provider.ProvisionResourcesAsync(AbortToken);

        // then
        await warmup.WarmUpAsync(AbortToken);
    }

    [Fact]
    public async Task should_consume_once_the_deployment_provisioned_the_topology()
    {
        // given
        var host = _Build();
        await using var _ = host.Provider;
        await host.Provider.ProvisionResourcesAsync(AbortToken);
        var js = new NatsJSContext(await fixture.GetConnectionAsync());

        // when
        await host.Provider.GetRequiredService<IBootstrapper>().BootstrapAsync(AbortToken);
        await js.PublishAsync(host.Subject, """{"Value":"first"}"""u8.ToArray(), cancellationToken: AbortToken);

        // then
        await host
            .Provider.GetRequiredService<OrderConsumer>()
            .Received.Task.WaitAsync(TimeSpan.FromSeconds(30), AbortToken);
    }

    private TopologyHost _Build()
    {
        var name = $"topology-{Guid.NewGuid():N}";
        var streamName = $"TOPOLOGY_{Guid.NewGuid():N}";
        var subject = NatsPhysicalAddress.Subject("", MessageLane.Queue, name);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<OrderConsumer>();
        services.AddHeadlessMessaging(setup =>
        {
            setup.UseNats(options =>
            {
                options.Servers = fixture.ConnectionString;

                // Limits retention keeps a message nothing consumed yet, so purge has something to remove.
                options.Streams.Own(streamName, stream => stream.Subjects(subject));
            });
            setup.UseInMemoryStorage();
            setup.Options.MinimumInboxGuarantee = InboxGuarantee.ProcessLocal;
        });
        services.ConfigureMessaging(messaging =>
        {
            messaging
                .Message(SignalTopic.FromRuntimeName<Order>(name), MessageLanes.Queue, "1")
                .OnQueue(queue => queue.RawPayload());
            messaging.AddModule<OrderModule>();
        });

        return new TopologyHost(
            services.BuildServiceProvider(),
            subject,
            streamName,
            NatsPhysicalAddress.QueueDurable("", name)
        );
    }

    private static async Task<List<IResourceProvisioner>> _ResourcesAsync(IServiceProvider provider)
    {
        var resources = new List<IResourceProvisioner>();

        foreach (var source in provider.GetServices<IResourceProvisionerSource>())
        {
            resources.AddRange(await source.GetProvisionersAsync(AbortToken));
        }

        return resources;
    }

    private static async Task<bool> _StreamExistsAsync(NatsJSContext js, string stream)
    {
        await foreach (var name in js.ListStreamNamesAsync(cancellationToken: AbortToken))
        {
            if (string.Equals(name, stream, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static async Task<bool> _ConsumerExistsAsync(NatsJSContext js, string stream, string durable)
    {
        await foreach (var name in js.ListConsumerNamesAsync(stream, AbortToken))
        {
            if (string.Equals(name, durable, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static async Task<long> _StoredMessagesAsync(NatsJSContext js, string stream) =>
        (await js.GetStreamAsync(stream, cancellationToken: AbortToken)).Info.State.Messages;

    private sealed record TopologyHost(ServiceProvider Provider, string Subject, string StreamName, string DurableName);

    public sealed record Order(string Value);

    public sealed class OrderModule : IMessagingModule
    {
        public static void Register(MessagingCatalogBuilder catalog) =>
            catalog.AddQueueConsumer<OrderConsumer, Order>(
                "tests.nats.topology",
                TestConsumerDispatch.FromServices<OrderConsumer, Order>()
            );
    }

    public sealed class OrderConsumer : IConsume<Order>
    {
        public TaskCompletionSource Received { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask<Result> ConsumeAsync(ConsumeContext<Order> context, CancellationToken cancellationToken)
        {
            Received.TrySetResult();

            return ValueTask.FromResult(Result.Success);
        }
    }
}
