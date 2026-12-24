// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Sms;
using Headless.Sms.Infobip;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Tests;

public sealed class InfobipSetupTests
{
    [Fact]
    public void action_overload_configures_options()
    {
        var services = new ServiceCollection();
        services.AddHeadlessSms(static setup =>
            setup.UseInfobip(static options =>
            {
                options.Sender = "SENDER";
                options.ApiKey = "api-key";
                options.BasePath = "https://example.test";
            })
        );
        using var provider = services.BuildServiceProvider();

        var options = provider.GetRequiredService<IOptionsMonitor<InfobipSmsOptions>>().CurrentValue;
        options.Sender.Should().Be("SENDER");
        options.ApiKey.Should().Be("api-key");
        options.BasePath.Should().Be("https://example.test");
    }

    [Fact]
    public void should_register_bulk_sender_through_setup()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Sender"] = "SENDER",
                    ["ApiKey"] = "api-key",
                    ["BasePath"] = "https://example.test",
                }
            )
            .Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessSms(setup => setup.UseInfobip(config));
        using var provider = services.BuildServiceProvider();

        provider.GetRequiredService<IBulkSmsSender>().Should().BeSameAs(provider.GetRequiredService<ISmsSender>());
    }
}
