// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Emails;
using Headless.Emails.Dev;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

public sealed class EmailsSetupBuilderTests
{
    [Fact]
    public void should_allow_setup_with_no_default_and_register_provider()
    {
        using var provider = _BuildProvider(static _ => { });

        provider.GetService<IEmailSender>().Should().BeNull();
        provider.GetRequiredService<IEmailSenderProvider>().RegisteredNames.Should().BeEmpty();
    }

    [Fact]
    public void should_not_register_default_email_sender_when_named_only_setup()
    {
        using var provider = _BuildProvider(static setup =>
            setup.AddNamed("sink", static instance => instance.UseDevelopment("out.txt"))
        );

        provider.GetService<IEmailSender>().Should().BeNull();
        provider.GetRequiredService<IEmailSenderProvider>().GetSender("sink").Should().BeOfType<DevEmailSender>();
    }

    [Fact]
    public void should_register_single_default_sender_and_singleton_provider()
    {
        using var provider = _BuildProvider(static setup => setup.UseNoop());

        provider.GetServices<IEmailSender>().Should().ContainSingle().Which.Should().BeOfType<NoopEmailSender>();
        var first = provider.GetRequiredService<IEmailSenderProvider>();
        first.Should().BeSameAs(provider.GetRequiredService<IEmailSenderProvider>());
        first.GetSenderOrNull("anything").Should().BeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void should_reject_repeated_registration_on_same_service_collection(bool withNamed)
    {
        var services = new ServiceCollection();
        services.AddHeadlessEmails(setup =>
        {
            setup.UseNoop();
            if (withNamed)
            {
                setup.AddNamed("sink", static instance => instance.UseDevelopment("out.txt"));
            }
        });

        var action = () => services.AddHeadlessEmails(static setup => setup.UseNoop());

        action.Should().Throw<InvalidOperationException>().WithMessage("*already called on this service collection*");
    }

    [Fact]
    public void should_be_reachable_via_email_sender_provider_when_named_keyed_registration()
    {
        var namedSender = Substitute.For<IEmailSender>();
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

        var senderProvider = provider.GetRequiredService<IEmailSenderProvider>();
        senderProvider.GetSender("marketing").Should().BeSameAs(namedSender);
        provider.GetRequiredKeyedService<IEmailSender>("marketing").Should().BeSameAs(namedSender);
        provider.GetRequiredService<IEmailSender>().Should().BeOfType<NoopEmailSender>();
    }

    [Theory]
    [InlineData("multiple-defaults", "*at most one default*", "*AddNamed*")]
    [InlineData("named-zero", "*'marketing' requires exactly one provider*UseAzure*", null)]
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
            services.AddHeadlessEmails(setup =>
            {
                switch (scenario)
                {
                    case "multiple-defaults":
                        setup.UseNoop();
                        setup.UseDevelopment("emails.txt");
                        break;
                    case "named-zero":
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
            services.AddHeadlessEmails(static setup =>
                setup.AddNamed(" ", static instance => instance.RegisterProvider(static _ => { }))
            );

        action.Should().Throw<ArgumentException>();
    }

    private static ServiceProvider _BuildProvider(Action<HeadlessEmailsSetupBuilder> configure)
    {
        var services = new ServiceCollection();
        services.AddHeadlessEmails(configure);

        return services.BuildServiceProvider();
    }
}
