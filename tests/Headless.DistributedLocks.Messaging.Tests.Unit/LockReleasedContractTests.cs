// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.DistributedLocks;
using Headless.Messaging;
using Headless.Messaging.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>
/// The release signal travels under the name the lock providers declare, so replicas and services sharing a broker
/// agree on the topic whatever naming conventions each host configures for its own messages.
/// </summary>
public sealed class LockReleasedContractTests : TestBase
{
    [Fact]
    public async Task should_publish_and_consume_under_the_declared_name_whatever_the_host_conventions()
    {
        // given - conventions that rename every message the host does not declare
        await using var harness = await MessagingTestHarness.CreateAsync(
            services =>
            {
                services.AddHeadlessDistributedLocks(setup => setup.UseInMemory().UseMessagingReleaseSignal());
                services.AddHeadlessMessaging(setup =>
                {
                    setup.UseInMemory();
                    setup.UseInMemoryStorage();
                    setup.Options.MinimumInboxGuarantee = InboxGuarantee.ProcessLocal;
                    setup.UseConventions(static conventions =>
                        conventions.UseKebabCaseMessageNames().WithMessageNameSuffix(".event")
                    );
                });
            },
            AbortToken
        );
        var locks = harness.ServiceProvider.GetRequiredService<IDistributedLock>();
        var resource = Faker.Random.AlphaNumeric(10);
        var lease = await locks.TryAcquireAsync(resource, cancellationToken: AbortToken);
        lease.Should().NotBeNull();

        // when - the lock's own release path publishes the signal
        await locks.ReleaseAsync(resource, lease!.LeaseId, AbortToken);

        // then
        var published = await harness.WaitForPublishedAsync<DistributedLockReleased>(cancellationToken: AbortToken);
        var consumed = await harness.WaitForConsumedAsync<DistributedLockReleased>(cancellationToken: AbortToken);
        published.MessageName.Should().Be("headless.locks.released");
        consumed.MessageName.Should().Be("headless.locks.released");
        harness
            .ServiceProvider.GetRequiredService<IConsumerRegistry>()
            .GetAll()
            .Should()
            .ContainSingle()
            .Which.MessageContractVersion.Should()
            .Be("1");
    }

    [Fact]
    public async Task should_publish_and_consume_under_the_prefixed_name_when_the_host_sets_a_message_name_prefix()
    {
        // given - unlike a naming convention, the host's message-name prefix covers framework messages
        await using var harness = await MessagingTestHarness.CreateAsync(
            services =>
            {
                services.AddHeadlessDistributedLocks(setup => setup.UseInMemory().UseMessagingReleaseSignal());
                services.AddHeadlessMessaging(setup =>
                {
                    setup.UseInMemory();
                    setup.UseInMemoryStorage();
                    setup.Options.MinimumInboxGuarantee = InboxGuarantee.ProcessLocal;
                    setup.Options.MessageNamePrefix = "app";
                });
            },
            AbortToken
        );
        var locks = harness.ServiceProvider.GetRequiredService<IDistributedLock>();
        var resource = Faker.Random.AlphaNumeric(10);
        var lease = await locks.TryAcquireAsync(resource, cancellationToken: AbortToken);
        lease.Should().NotBeNull();

        // when
        await locks.ReleaseAsync(resource, lease!.LeaseId, AbortToken);

        // then
        var published = await harness.WaitForPublishedAsync<DistributedLockReleased>(cancellationToken: AbortToken);
        var consumed = await harness.WaitForConsumedAsync<DistributedLockReleased>(cancellationToken: AbortToken);
        published.MessageName.Should().Be("app.headless.locks.released");
        consumed.MessageName.Should().Be("app.headless.locks.released");
    }

    [Fact]
    public async Task should_still_fail_startup_on_a_queue_only_default_transport()
    {
        // given — lock release signal requires Bus delivery and is never skipped on a Queue-only default
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessDistributedLocks(static setup => setup.UseInMemory().UseMessagingReleaseSignal());
        services.AddHeadlessMessaging(static setup =>
        {
            setup.UseInMemory();
            setup.UseInMemoryStorage();
            setup.Options.MinimumInboxGuarantee = InboxGuarantee.ProcessLocal;
        });

        foreach (
            var descriptor in services
                .Where(static d =>
                    !d.IsKeyedService
                    && (
                        d.ServiceType == typeof(IBusTransport)
                        || (
                            d.ServiceType == typeof(MessagingProviderCapabilities)
                            && d.ImplementationInstance
                                is MessagingProviderCapabilities { Role: MessagingProviderRole.Transport }
                        )
                    )
                )
                .ToList()
        )
        {
            services.Remove(descriptor);
        }

        services.AddMessagingProviderCapabilities(
            MessagingProviderCapabilities.Transport(
                "QueueOnly",
                [MessageLane.Queue],
                supportsIndependentLaneTopology: false
            )
        );

        await using var provider = services.BuildServiceProvider();

        // when
        var act = () => provider.GetRequiredService<IBootstrapper>().BootstrapAsync(AbortToken);

        // then
        await act.Should().ThrowAsync<MessagingConfigurationException>().WithMessage("*Bus*QueueOnly*");
    }
}
