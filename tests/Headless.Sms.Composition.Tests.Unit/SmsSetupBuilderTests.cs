// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Sms;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

public sealed class SmsSetupBuilderTests
{
    [Fact]
    public void should_allow_setup_with_no_default_and_register_provider()
    {
        using var provider = _BuildProvider(static _ => { });

        provider.GetService<ISmsSender>().Should().BeNull();
        provider.GetRequiredService<ISmsSenderProvider>().RegisteredNames.Should().BeEmpty();
    }

    [Fact]
    public void should_not_register_default_sms_sender_when_named_only_setup()
    {
        using var provider = _BuildProvider(static setup =>
            setup.AddNamed("audit", static instance => instance.UseNoop())
        );

        provider.GetService<ISmsSender>().Should().BeNull();
        provider.GetRequiredService<ISmsSenderProvider>().GetSender("audit").Should().NotBeNull();
        provider.GetRequiredKeyedService<ISmsSender>("audit").Should().NotBeNull();
    }

    [Fact]
    public void should_leave_the_service_collection_unchanged_when_throwing_setup()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        var countBefore = services.Count;

        var action = () =>
            services.AddHeadlessSms(static setup =>
            {
                setup.UseNoop();
                setup.UseDevelopment("sms.txt");
                setup.AddNamed("audit", static instance => instance.UseNoop());
            });

        action.Should().Throw<InvalidOperationException>().WithMessage("*at most one default*");
        services.Should().HaveCount(countBefore);
        services.Should().NotContain(static d => d.ServiceType == typeof(ISmsSender));
        services.Should().NotContain(static d => d.ServiceType == typeof(ISmsSenderProvider));
    }

    [Fact]
    public void should_register_single_default_sender_and_singleton_provider()
    {
        using var provider = _BuildProvider(static setup => setup.UseNoop());

        provider.GetServices<ISmsSender>().Should().ContainSingle();
        var first = provider.GetRequiredService<ISmsSenderProvider>();
        first.Should().BeSameAs(provider.GetRequiredService<ISmsSenderProvider>());
        first.GetSenderOrNull("anything").Should().BeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void should_reject_repeated_registration_on_same_service_collection(bool withNamed)
    {
        var services = new ServiceCollection();
        services.AddHeadlessSms(setup =>
        {
            setup.UseNoop();
            if (withNamed)
            {
                setup.AddNamed("sink", static instance => instance.UseDevelopment("out.txt"));
            }
        });

        var action = () => services.AddHeadlessSms(static setup => setup.UseNoop());

        action.Should().Throw<InvalidOperationException>().WithMessage("*already called on this service collection*");
    }

    [Fact]
    public void should_be_reachable_via_sms_sender_provider_when_named_keyed_registration()
    {
        var namedSender = Substitute.For<ISmsSender>();
        using var provider = _BuildProvider(setup =>
        {
            setup.UseNoop();
            setup.AddNamed(
                "marketing",
                instance =>
                {
                    var name = instance.Name;
                    instance.RegisterProvider(svc => svc.AddKeyedSingleton(name, namedSender));
                }
            );
        });

        var senderProvider = provider.GetRequiredService<ISmsSenderProvider>();
        senderProvider.GetSender("marketing").Should().BeSameAs(namedSender);
        provider.GetRequiredKeyedService<ISmsSender>("marketing").Should().BeSameAs(namedSender);
        provider.GetRequiredService<ISmsSender>().Should().NotBeSameAs(namedSender);
    }

    [Theory]
    [InlineData("multiple-defaults", "*at most one default*", "*AddNamed*")]
    [InlineData("named-zero", "*'marketing' requires exactly one provider*UseTwilio*", null)]
    [InlineData("named-multiple", "*Multiple providers*'marketing'*", null)]
    [InlineData("named-duplicate", "*'marketing'*already configured*", null)]
    public void should_reject_invalid_builder_configuration(
        string scenario,
        string expectedMessage,
        string? extraMessage
    )
    {
        var services = new ServiceCollection();

        var action = () =>
            services.AddHeadlessSms(setup =>
            {
                switch (scenario)
                {
                    case "multiple-defaults":
                        setup.UseNoop();
                        setup.UseDevelopment("sms.txt");
                        break;
                    case "named-zero":
                        setup.UseNoop();
                        setup.AddNamed("marketing", static _ => { });
                        break;
                    case "named-multiple":
                        setup.AddNamed(
                            "marketing",
                            static instance =>
                            {
                                instance.RegisterProvider(static _ => { });
                                instance.RegisterProvider(static _ => { });
                            }
                        );
                        break;
                    case "named-duplicate":
                        setup.UseNoop();
                        setup.AddNamed("marketing", static instance => instance.RegisterProvider(static _ => { }));
                        setup.AddNamed("marketing", static instance => instance.RegisterProvider(static _ => { }));
                        break;
                    default:
                        throw new ArgumentOutOfRangeException(nameof(scenario));
                }
            });

        var assertion = action.Should().Throw<InvalidOperationException>().WithMessage(expectedMessage);
        if (extraMessage is not null)
        {
            assertion.WithMessage(extraMessage);
        }
    }

    [Fact]
    public void should_reject_whitespace_name_when_add_named()
    {
        var services = new ServiceCollection();

        var action = () =>
            services.AddHeadlessSms(static setup =>
                setup.AddNamed(" ", static instance => instance.RegisterProvider(static _ => { }))
            );

        action.Should().Throw<ArgumentException>();
    }

    private static ServiceProvider _BuildProvider(Action<HeadlessSmsSetupBuilder> configure)
    {
        var services = new ServiceCollection();
        services.AddHeadlessSms(configure);

        return services.BuildServiceProvider();
    }
}
