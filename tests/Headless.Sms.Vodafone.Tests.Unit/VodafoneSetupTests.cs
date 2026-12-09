// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Sms;
using Headless.Sms.Vodafone;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Tests;

public sealed class VodafoneSetupTests
{
    [Fact]
    public void action_overload_configures_options()
    {
        var services = new ServiceCollection();
        services.AddHeadlessSms(static setup =>
            setup.UseVodafone(static options =>
            {
                options.Sender = "SENDER";
                options.AccountId = "account";
                options.Password = "password";
                options.SecureHash = "secure-hash";
            })
        );
        using var provider = services.BuildServiceProvider();

        var options = provider.GetRequiredService<IOptionsMonitor<VodafoneSmsOptions>>().CurrentValue;
        options.Sender.Should().Be("SENDER");
        options.AccountId.Should().Be("account");
        options.Password.Should().Be("password");
        options.SecureHash.Should().Be("secure-hash");
    }

    [Fact]
    public void should_register_bulk_sender_through_setup()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["SendSmsEndpoint"] = "https://example.test/sms",
                    ["Sender"] = "SENDER",
                    ["AccountId"] = "account",
                    ["Password"] = "password",
                    ["SecureHash"] = "secure-hash",
                }
            )
            .Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessSms(setup => setup.UseVodafone(config));
        using var provider = services.BuildServiceProvider();

        provider.GetRequiredService<IBulkSmsSender>().Should().BeSameAs(provider.GetRequiredService<ISmsSender>());
    }
}
