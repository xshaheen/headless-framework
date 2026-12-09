// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Sms;
using Headless.Sms.VictoryLink;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Tests;

public sealed class VictoryLinkSetupTests
{
    [Fact]
    public void action_overload_configures_options()
    {
        var services = new ServiceCollection();
        services.AddHeadlessSms(static setup =>
            setup.UseVictoryLink(static options =>
            {
                options.Sender = "SENDER";
                options.UserName = "user";
                options.Password = "password";
            })
        );
        using var provider = services.BuildServiceProvider();

        var options = provider.GetRequiredService<IOptionsMonitor<VictoryLinkSmsOptions>>().CurrentValue;
        options.Sender.Should().Be("SENDER");
        options.UserName.Should().Be("user");
        options.Password.Should().Be("password");
    }

    [Fact]
    public void should_register_bulk_sender_through_setup()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Endpoint"] = "https://example.test/sms",
                    ["Sender"] = "SENDER",
                    ["UserName"] = "user",
                    ["Password"] = "password",
                }
            )
            .Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessSms(setup => setup.UseVictoryLink(config));
        using var provider = services.BuildServiceProvider();

        provider.GetRequiredService<IBulkSmsSender>().Should().BeSameAs(provider.GetRequiredService<ISmsSender>());
    }
}
