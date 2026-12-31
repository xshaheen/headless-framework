// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.ComponentModel;
using Headless.Messaging;
using Headless.Testing.Tests;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Fixture = Headless.Messaging.GeneratedModuleFixture;

namespace Tests.Registration;

/// <summary>
/// Covers per-key sequencing a host tunes onto a declared consumer by identity, from <c>Tune</c> and from
/// <c>Headless:Messaging:Consumers:{identity}:Sequential</c> configuration.
/// </summary>
public sealed class ConsumerSequentialTuningTests : TestBase
{
    private const string _Ledger = Fixture.LedgerProjection.Identity;
    private const string _ConfigurationKey = $"Headless:Messaging:Consumers:{_Ledger}:Sequential";
    private const string _KeyFailureKey = $"Headless:Messaging:Consumers:{_Ledger}:KeyFailure";

    [Fact]
    public void should_leave_an_untuned_consumer_unsequenced()
    {
        // given
        using var provider = _BuildProvider();

        // when
        var consumers = provider.GetRequiredService<ConsumerRegistry>().GetAll();

        // then
        consumers.Should().OnlyContain(x => !x.Sequential);
    }

    [Fact]
    public void should_make_every_message_of_the_tuned_identity_sequential()
    {
        // given
        using var provider = _BuildProvider(setup =>
            setup.Tune(_Ledger, consumer => consumer.Concurrency(8).Sequential())
        );

        // when
        var ledger = _LedgerConsumers(provider);
        var descriptors = provider
            .GetRequiredService<IConsumerServiceSelector>()
            .SelectCandidates()
            .Where(x => string.Equals(x.ConsumerIdentity, _Ledger, StringComparison.Ordinal))
            .ToList();

        // then
        ledger.Should().HaveCount(2).And.OnlyContain(x => x.Sequential && x.Concurrency == 8);
        descriptors.Should().HaveCount(2).And.OnlyContain(x => x.Sequential && x.Concurrency == 8);
    }

    [Fact]
    public void should_let_a_later_tuning_turn_sequencing_off()
    {
        // given
        using var provider = _BuildProvider(setup =>
        {
            setup.Tune(_Ledger, consumer => consumer.Sequential());
            setup.Tune(_Ledger, consumer => consumer.Concurrency(2));
            setup.Tune(_Ledger, consumer => consumer.Sequential(enabled: false));
        });

        // when
        var ledger = _LedgerConsumers(provider);

        // then
        ledger.Should().OnlyContain(x => !x.Sequential && x.Concurrency == 2);
    }

    [Theory]
    [InlineData("true", false, true)]
    [InlineData("True", false, true)]
    [InlineData("false", true, false)]
    public void should_apply_configuration_over_the_tuned_value(string configured, bool tuned, bool expected)
    {
        // given
        using var provider = _BuildProvider(
            setup => setup.Tune(_Ledger, consumer => consumer.Sequential(tuned)),
            _Configuration((_ConfigurationKey, configured))
        );

        // when
        var ledger = _LedgerConsumers(provider);

        // then
        ledger.Should().OnlyContain(x => x.Sequential == expected);
    }

    [Theory]
    [InlineData("yes")]
    [InlineData("1")]
    [InlineData("")]
    public void should_fail_startup_on_a_configured_value_that_is_not_a_boolean(string configured)
    {
        // given
        using var provider = _BuildProvider(configureServices: _Configuration((_ConfigurationKey, configured)));

        // when
        var act = () => provider.GetRequiredService<ConsumerRegistry>();

        // then
        act.Should().Throw<InvalidOperationException>().WithMessage("*Sequential' must be true or false*");
    }

    [Fact]
    public void should_fail_startup_when_tune_makes_an_every_instance_consumer_sequential()
    {
        // given
        using var provider = _BuildProvider(setup =>
            setup.Tune(Fixture.InvoiceProjection.Identity, consumer => consumer.Sequential())
        );

        // when
        var act = () => provider.GetRequiredService<ConsumerRegistry>();

        // then
        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage(
                $"*Tune gives every-instance consumer '{Fixture.InvoiceProjection.Identity}' per-key sequencing*"
            );
    }

    [Fact]
    public void should_fail_startup_when_configuration_makes_an_every_instance_consumer_sequential()
    {
        // given
        using var provider = _BuildProvider(
            configureServices: _Configuration(
                ($"Headless:Messaging:Consumers:{Fixture.InvoiceProjection.Identity}:Sequential", "true")
            )
        );

        // when
        var act = () => provider.GetRequiredService<ConsumerRegistry>();

        // then
        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage($"*gives every-instance consumer '{Fixture.InvoiceProjection.Identity}' per-key sequencing*");
    }

    [Fact]
    public void should_accept_turning_sequencing_off_on_an_every_instance_consumer()
    {
        // given
        using var provider = _BuildProvider(setup =>
            setup.Tune(Fixture.InvoiceProjection.Identity, consumer => consumer.Sequential(enabled: false))
        );

        // when
        var act = () => provider.GetRequiredService<ConsumerRegistry>();

        // then
        act.Should().NotThrow();
    }

    [Fact]
    public void should_release_the_key_of_a_sequential_consumer_by_default()
    {
        // given
        using var provider = _BuildProvider(setup => setup.Tune(_Ledger, consumer => consumer.Sequential()));

        // when
        var ledger = _LedgerConsumers(provider);

        // then
        ledger.Should().OnlyContain(x => x.KeyFailure == KeyFailure.Release);
    }

    [Fact]
    public void should_park_the_key_of_every_message_of_a_consumer_tuned_to_park()
    {
        // given
        using var provider = _BuildProvider(setup =>
            setup.Tune(_Ledger, consumer => consumer.Sequential(onTerminalFailure: KeyFailure.Park))
        );

        // when
        var ledger = _LedgerConsumers(provider);
        var descriptors = provider
            .GetRequiredService<IConsumerServiceSelector>()
            .SelectCandidates()
            .Where(x => string.Equals(x.ConsumerIdentity, _Ledger, StringComparison.Ordinal))
            .ToList();

        // then
        ledger.Should().HaveCount(2).And.OnlyContain(x => x.Sequential && x.KeyFailure == KeyFailure.Park);
        descriptors.Should().HaveCount(2).And.OnlyContain(x => x.KeyFailure == KeyFailure.Park);
    }

    [Fact]
    public void should_keep_parking_when_a_later_tuning_names_no_key_failure()
    {
        // given: a module parks its keys, and the host repeats Sequential() for a reason of its own
        using var provider = _BuildProvider(setup =>
        {
            setup.Tune(_Ledger, consumer => consumer.Sequential(onTerminalFailure: KeyFailure.Park));
            setup.Tune(_Ledger, consumer => consumer.Sequential());
        });

        // when
        var ledger = _LedgerConsumers(provider);

        // then
        ledger.Should().OnlyContain(x => x.Sequential && x.KeyFailure == KeyFailure.Park);
    }

    [Fact]
    public void should_turn_parking_off_when_a_later_tuning_turns_sequencing_off()
    {
        // given
        using var provider = _BuildProvider(setup =>
        {
            setup.Tune(_Ledger, consumer => consumer.Sequential(onTerminalFailure: KeyFailure.Park));
            setup.Tune(_Ledger, consumer => consumer.Sequential(enabled: false));
        });

        // when
        var ledger = _LedgerConsumers(provider);

        // then
        ledger.Should().OnlyContain(x => !x.Sequential && x.KeyFailure == KeyFailure.Release);
    }

    [Fact]
    public void should_turn_parking_off_when_the_same_tuning_turns_sequencing_off()
    {
        // given
        using var provider = _BuildProvider(setup =>
            setup.Tune(_Ledger, consumer =>
                consumer.Sequential(onTerminalFailure: KeyFailure.Park).Sequential(enabled: false)
            )
        );

        // when
        var ledger = _LedgerConsumers(provider);

        // then
        ledger.Should().OnlyContain(x => !x.Sequential && x.KeyFailure == KeyFailure.Release);
    }

    [Fact]
    public void should_refuse_a_key_failure_that_is_not_defined()
    {
        // given
        var act = () =>
            _BuildProvider(setup =>
                setup.Tune(_Ledger, consumer => consumer.Sequential(onTerminalFailure: (KeyFailure)42))
            );

        // then
        act.Should().Throw<InvalidEnumArgumentException>().WithMessage("*onTerminalFailure*");
    }

    [Theory]
    [InlineData("Park", KeyFailure.Release, KeyFailure.Park)]
    [InlineData("park", KeyFailure.Release, KeyFailure.Park)]
    [InlineData("Release", KeyFailure.Park, KeyFailure.Release)]
    public void should_apply_the_configured_key_failure_over_the_tuned_one(
        string configured,
        KeyFailure tuned,
        KeyFailure expected
    )
    {
        // given
        using var provider = _BuildProvider(
            setup => setup.Tune(_Ledger, consumer => consumer.Sequential(onTerminalFailure: tuned)),
            _Configuration((_KeyFailureKey, configured))
        );

        // when
        var ledger = _LedgerConsumers(provider);

        // then
        ledger.Should().OnlyContain(x => x.Sequential && x.KeyFailure == expected);
    }

    [Theory]
    [InlineData("hold")]
    [InlineData("1")]
    [InlineData("")]
    public void should_fail_startup_on_a_configured_key_failure_that_is_not_a_mode(string configured)
    {
        // given
        using var provider = _BuildProvider(
            setup => setup.Tune(_Ledger, consumer => consumer.Sequential()),
            _Configuration((_KeyFailureKey, configured))
        );

        // when
        var act = () => provider.GetRequiredService<ConsumerRegistry>();

        // then
        act.Should().Throw<InvalidOperationException>().WithMessage("*KeyFailure' must be Release or Park*");
    }

    [Fact]
    public void should_fail_startup_when_a_consumer_parks_without_being_sequential()
    {
        // given
        using var provider = _BuildProvider(configureServices: _Configuration((_KeyFailureKey, "Park")));

        // when
        var act = () => provider.GetRequiredService<ConsumerRegistry>();

        // then
        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage($"*Consumer '{_Ledger}' parks a key after a failure but is not sequential*");
    }

    [Fact]
    public void should_turn_parking_off_when_configuration_turns_sequencing_off()
    {
        // given
        using var provider = _BuildProvider(
            setup => setup.Tune(_Ledger, consumer => consumer.Sequential(onTerminalFailure: KeyFailure.Park)),
            _Configuration((_ConfigurationKey, "false"))
        );

        // when
        var ledger = _LedgerConsumers(provider);

        // then
        ledger.Should().OnlyContain(x => !x.Sequential && x.KeyFailure == KeyFailure.Release);
    }

    [Fact]
    public void should_fail_startup_when_configuration_makes_an_every_instance_consumer_park()
    {
        // given
        using var provider = _BuildProvider(
            configureServices: _Configuration(
                ($"Headless:Messaging:Consumers:{Fixture.InvoiceProjection.Identity}:KeyFailure", "Park")
            )
        );

        // when
        var act = () => provider.GetRequiredService<ConsumerRegistry>();

        // then
        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage($"*gives every-instance consumer '{Fixture.InvoiceProjection.Identity}' per-key sequencing*");
    }

    private static Action<IServiceCollection> _Configuration(params (string Key, string Value)[] entries) =>
        services =>
            services.AddSingleton<IConfiguration>(
                new ConfigurationBuilder()
                    .AddInMemoryCollection(entries.Select(x => new KeyValuePair<string, string?>(x.Key, x.Value)))
                    .Build()
            );

    private static List<ConsumerMetadata> _LedgerConsumers(IServiceProvider provider) =>
        [
            .. provider
                .GetRequiredService<ConsumerRegistry>()
                .GetAll()
                .Where(x => string.Equals(x.ConsumerIdentity, _Ledger, StringComparison.Ordinal)),
        ];

    private static ServiceProvider _BuildProvider(
        Action<Headless.Messaging.MessagingSetupBuilder>? configure = null,
        Action<IServiceCollection>? configureServices = null
    )
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<Fixture.FixtureProbe>();
        configureServices?.Invoke(services);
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
