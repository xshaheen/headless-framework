// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Coordination;
using Headless.Hosting;
using Headless.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Tests;

public sealed class CoordinationSetupBuilderTests
{
    [Fact]
    public void should_reject_setup_when_provider_is_missing()
    {
        // given
        var services = new ServiceCollection();

        // when
        var action = () => services.AddHeadlessCoordination(static _ => { });

        // then
        action
            .Should()
            .Throw<InvalidOperationException>()
            .WithMessage("*exactly one provider*")
            .WithMessage("*UsePostgreSql*")
            .WithMessage("*UseRedis*")
            .WithMessage("*UseSqlite*")
            .WithMessage("*UseSqlServer*");
    }

    [Fact]
    public void should_reject_setup_when_multiple_providers_are_configured()
    {
        // given
        var services = new ServiceCollection();

        // when
        var action = () =>
            services.AddHeadlessCoordination(setup =>
            {
                setup.RegisterExtension(new FakeCoordinationProviderOptionsExtension());
                setup.RegisterExtension(new FakeCoordinationProviderOptionsExtension());
            });

        // then
        action.Should().Throw<InvalidOperationException>().WithMessage("*Multiple providers*");
    }

    [Fact]
    public void should_reject_repeated_provider_registration_on_same_service_collection()
    {
        // given
        var services = new ServiceCollection();
        services.AddHeadlessCoordination(setup =>
            setup.RegisterExtension(new FakeCoordinationProviderOptionsExtension())
        );

        // when
        var action = () =>
            services.AddHeadlessCoordination(setup =>
                setup.RegisterExtension(new FakeCoordinationProviderOptionsExtension())
            );

        // then
        action.Should().Throw<InvalidOperationException>().WithMessage("*Multiple providers*");
    }

    [Fact]
    public void should_put_the_host_prefix_in_front_of_the_coordination_key_prefix()
    {
        // given
        var services = new ServiceCollection();
        services.ConfigureHeadlessPrefix("wt1");

        // when
        services.AddHeadlessCoordination(setup =>
            setup.RegisterExtension(new FakeCoordinationProviderOptionsExtension())
        );
        using var provider = services.BuildServiceProvider();

        // then
        provider.GetRequiredService<IOptions<CoordinationOptions>>().Value.KeyPrefix.Should().Be("wt1:coordination:");
    }

    [Fact]
    public void should_leave_the_coordination_key_prefix_unchanged_when_the_host_has_no_prefix()
    {
        // given
        var services = new ServiceCollection();

        // when
        services.AddHeadlessCoordination(setup =>
            setup.RegisterExtension(new FakeCoordinationProviderOptionsExtension())
        );
        using var provider = services.BuildServiceProvider();

        // then
        provider.GetRequiredService<IOptions<CoordinationOptions>>().Value.KeyPrefix.Should().Be("coordination:");
    }

    [Fact]
    public void should_use_coordination_membership_when_coordination_is_registered_before_messaging()
    {
        // given
        var services = new ServiceCollection();
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));

        // when
        services.AddHeadlessCoordination(setup =>
            setup.RegisterExtension(new FakeCoordinationProviderOptionsExtension())
        );
        services.AddHeadlessMessaging(_ => { });
        using var provider = services.BuildServiceProvider();

        // then
        provider.GetRequiredService<INodeMembership>().Should().BeOfType<MembershipService>();
    }

    [Fact]
    public void should_use_coordination_membership_when_messaging_is_registered_before_coordination()
    {
        // given
        var services = new ServiceCollection();
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));

        // when
        services.AddHeadlessMessaging(_ => { });
        services.AddHeadlessCoordination(setup =>
            setup.RegisterExtension(new FakeCoordinationProviderOptionsExtension())
        );
        using var provider = services.BuildServiceProvider();

        // then
        provider.GetRequiredService<INodeMembership>().Should().BeOfType<MembershipService>();
    }

    [Fact]
    public void should_register_the_membership_heartbeat_by_default()
    {
        // given
        var services = new ServiceCollection();
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));

        // when
        services.AddHeadlessCoordination(setup =>
            setup.RegisterExtension(new FakeCoordinationProviderOptionsExtension())
        );
        using var provider = services.BuildServiceProvider();

        // then
        provider.GetServices<IHostedService>().Should().ContainSingle(x => x is MembershipHeartbeatBackgroundService);
    }

    [Fact]
    public void should_not_register_the_membership_heartbeat_when_disabled()
    {
        // given
        var services = new ServiceCollection();
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));

        // when
        services.AddHeadlessCoordination(setup =>
            setup.DisableMembershipHeartbeat().RegisterExtension(new FakeCoordinationProviderOptionsExtension())
        );
        using var provider = services.BuildServiceProvider();

        // then
        provider.GetServices<IHostedService>().Should().NotContain(x => x is MembershipHeartbeatBackgroundService);
        provider.GetService<IMembershipHeartbeat>().Should().BeNull();
        provider.GetRequiredService<INodeMembership>().Should().BeOfType<MembershipService>();
    }

    [Fact]
    public void should_register_membership_heartbeat_signal_when_heartbeat_is_enabled()
    {
        // given
        var services = new ServiceCollection();
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));

        // when
        services.AddHeadlessCoordination(setup =>
            setup.RegisterExtension(new FakeCoordinationProviderOptionsExtension())
        );
        using var provider = services.BuildServiceProvider();

        // then
        var heartbeat = provider.GetRequiredService<IMembershipHeartbeat>();
        heartbeat.Should().BeSameAs(provider.GetRequiredService<MembershipHeartbeatBackgroundService>());
    }

    [Fact]
    public void should_report_the_membership_heartbeat_disabled_when_the_setup_disables_it()
    {
        // given
        var services = new ServiceCollection();

        // when
        services.AddHeadlessCoordination(setup =>
            setup.DisableMembershipHeartbeat().RegisterExtension(new FakeCoordinationProviderOptionsExtension())
        );

        // then
        services.IsMembershipHeartbeatDisabled().Should().BeTrue();
    }

    [Fact]
    public void should_not_report_the_membership_heartbeat_disabled_when_the_setup_keeps_it()
    {
        // given
        var services = new ServiceCollection();

        // when
        services.AddHeadlessCoordination(setup =>
            setup.RegisterExtension(new FakeCoordinationProviderOptionsExtension())
        );

        // then
        services.IsMembershipHeartbeatDisabled().Should().BeFalse();
    }

    [Fact]
    public void should_not_report_the_membership_heartbeat_disabled_when_coordination_is_not_registered()
    {
        // given
        var services = new ServiceCollection();

        // when
        services.AddSingleton<INodeMembership, NullNodeMembership>();

        // then
        services.IsMembershipHeartbeatDisabled().Should().BeFalse();
    }

    [Fact]
    public void should_default_the_storage_schema_to_the_shared_headless_schema()
    {
        new CoordinationStorageOptions().Schema.Should().Be("headless");
    }

    private sealed class FakeCoordinationProviderOptionsExtension : ICoordinationProviderOptionsExtension
    {
        public string ProviderName => "Fake";

        public void AddServices(IServiceCollection services)
        {
            services.AddCoordinationCore<FakeMembershipStore>();
        }
    }
}
