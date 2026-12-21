// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Fixture = Headless.Messaging.GeneratedModuleFixture;

namespace Tests.Registration;

/// <summary>
/// Covers the effective per-consumer settings a host reads through the public <see cref="IConsumerRegistry"/>: the
/// sequential flag and the failure policy after <c>Tune</c> and the host default resolve.
/// </summary>
public sealed class ConsumerRegistryEffectiveSettingsTests : TestBase
{
    [Fact]
    public void should_expose_the_tuned_sequential_flag_and_failure_policy_through_the_registry()
    {
        // given
        using var provider = _BuildProvider(setup =>
            setup.Tune(Fixture.LedgerProjection.Identity, consumer =>
                consumer.Sequential().FailurePolicy(policy => policy.Immediate(3))
            )
        );

        // when
        var ledger = _Consumers(provider, Fixture.LedgerProjection.Identity);

        // then
        ledger.Should().HaveCount(2);
        ledger.Should().OnlyContain(x => x.Sequential);
        ledger.Should().OnlyContain(x => x.FailurePolicy != null && x.FailurePolicy.ImmediateRetries == 3);
        ledger.Should().OnlyContain(x => x.FailurePolicy != null && x.FailurePolicy.DelayedRetries == 0);
    }

    [Fact]
    public void should_expose_the_defaults_through_the_registry_for_an_untuned_consumer()
    {
        // given
        using var provider = _BuildProvider(setup =>
            setup.Tune(Fixture.LedgerProjection.Identity, consumer => consumer.Sequential())
        );

        // when
        var issueInvoice = _Consumers(provider, Fixture.IssueInvoice.Identity).Single();

        // then
        issueInvoice.Sequential.Should().BeFalse();
        var policy = issueInvoice.FailurePolicy;
        policy.Should().NotBeNull();
        policy.ImmediateRetries.Should().Be(2);
        policy.DelayedRetries.Should().Be(5);
        policy.DelayedInitialDelay.Should().Be(TimeSpan.FromSeconds(30));
        policy.DelayedMaxDelay.Should().Be(TimeSpan.FromMinutes(15));
    }

    [Fact]
    public void should_expose_no_failure_policy_for_an_every_instance_consumer()
    {
        // given
        using var provider = _BuildProvider();

        // when
        var invoice = _Consumers(provider, Fixture.InvoiceProjection.Identity).Single();

        // then
        invoice.EveryInstance.Should().BeTrue();
        invoice.Sequential.Should().BeFalse();
        invoice.FailurePolicy.Should().BeNull();
    }

    private static List<ConsumerMetadata> _Consumers(IServiceProvider provider, string identity) =>
        [
            .. provider
                .GetRequiredService<IConsumerRegistry>()
                .GetAll()
                .Where(x => string.Equals(x.ConsumerIdentity, identity, StringComparison.Ordinal)),
        ];

    private static ServiceProvider _BuildProvider(Action<MessagingSetupBuilder>? configure = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<Fixture.FixtureProbe>();
        services.AddHeadlessMessaging(setup =>
        {
            setup.UseInMemory();
            setup.UseProcessLocalInMemoryStorage();
            setup.AddModule<Fixture.MessagingModule>();
            configure?.Invoke(setup);
        });

        return services.BuildServiceProvider();
    }
}
