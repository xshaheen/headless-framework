// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging;
using Headless.Testing.Tests;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Fixture = Headless.Messaging.GeneratedModuleFixture;

namespace Tests.Registration;

/// <summary>
/// Covers how one consumer opts out of the Development and Test rehearsal, from <c>Tune</c> and from
/// <c>Headless:Messaging:Consumers:{identity}:Rehearse</c> configuration. The inbox conformance suites prove what the
/// setting does to a delivery.
/// </summary>
public sealed class ConsumerRehearsalTuningTests : TestBase
{
    private const string _Ledger = Fixture.LedgerProjection.Identity;
    private const string _ConfigurationKey = $"Headless:Messaging:Consumers:{_Ledger}:Rehearse";

    [Fact]
    public void should_rehearse_an_untuned_consumer()
    {
        using var provider = _BuildProvider();

        _Descriptors(provider).Should().NotBeEmpty().And.OnlyContain(x => x.Rehearse);
    }

    [Fact]
    public void should_opt_every_message_of_the_tuned_identity_out()
    {
        using var provider = _BuildProvider(setup => setup.Tune(_Ledger, consumer => consumer.Rehearse(false)));

        var ledger = _Descriptors(provider)
            .ToLookup(x => string.Equals(x.ConsumerIdentity, _Ledger, StringComparison.Ordinal));

        ledger[true].Should().HaveCount(2).And.OnlyContain(x => !x.Rehearse);
        ledger[false].Should().NotBeEmpty().And.OnlyContain(x => x.Rehearse);
    }

    [Theory]
    [InlineData("true", false, true)]
    [InlineData("false", true, false)]
    public void should_apply_configuration_over_the_tuned_value(string configured, bool tuned, bool expected)
    {
        using var provider = _BuildProvider(
            setup => setup.Tune(_Ledger, consumer => consumer.Rehearse(tuned)),
            (_ConfigurationKey, configured)
        );

        _Descriptors(provider)
            .Where(x => string.Equals(x.ConsumerIdentity, _Ledger, StringComparison.Ordinal))
            .Should()
            .OnlyContain(x => x.Rehearse == expected);
    }

    [Fact]
    public void should_fail_startup_on_a_configured_value_that_is_not_a_boolean()
    {
        using var provider = _BuildProvider(configuration: (_ConfigurationKey, "no"));

        var act = () => provider.GetRequiredService<ConsumerRegistry>();

        act.Should().Throw<InvalidOperationException>().WithMessage("*Rehearse' must be true or false*");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void should_refuse_the_setting_on_an_every_instance_consumer(bool enabled)
    {
        using var provider = _BuildProvider(setup =>
            setup.Tune(Fixture.InvoiceProjection.Identity, consumer => consumer.Rehearse(enabled))
        );

        var act = () => provider.GetRequiredService<ConsumerRegistry>();

        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage(
                $"*Tune gives every-instance consumer '{Fixture.InvoiceProjection.Identity}' a rehearsal setting*"
            );
    }

    private static List<ConsumerExecutorDescriptor> _Descriptors(IServiceProvider provider) =>
        [.. provider.GetRequiredService<IConsumerServiceSelector>().SelectCandidates()];

    private static ServiceProvider _BuildProvider(
        Action<MessagingSetupBuilder>? configure = null,
        (string Key, string Value)? configuration = null
    )
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<Fixture.FixtureProbe>();
        if (configuration is var (key, value))
        {
            services.AddSingleton<IConfiguration>(
                new ConfigurationBuilder()
                    .AddInMemoryCollection([new KeyValuePair<string, string?>(key, value)])
                    .Build()
            );
        }

        services.AddHeadlessMessaging(setup =>
        {
            setup.UseInMemory();
            setup.UseProcessLocalInMemoryStorage();
            setup.AddModule<Fixture.FixtureModule>();
            configure?.Invoke(setup);
        });

        return services.BuildServiceProvider();
    }
}
