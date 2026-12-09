// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Amazon;
using Amazon.Extensions.NETCore.Setup;
using Amazon.Runtime;
using Amazon.SimpleNotificationService;
using Headless.Sms;
using Headless.Sms.Aws;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Tests;

public sealed class AwsSnsNamedSetupTests
{
    private static AWSOptions _AwsOptions(RegionEndpoint? region = null)
    {
        return new()
        {
            Region = region ?? RegionEndpoint.USEast1,
            Credentials = new BasicAWSCredentials("fake-access-key", "fake-secret-key"),
        };
    }

    private static IConfiguration _Config(string senderId)
    {
        return new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>(StringComparer.Ordinal) { ["SenderId"] = senderId })
            .Build();
    }

    private static ServiceProvider _BuildProvider(
        Action<HeadlessSmsSetupBuilder> configure,
        RegionEndpoint? ambientRegion = null
    )
    {
        var services = new ServiceCollection();
        services.AddLogging();
        if (ambientRegion is not null)
        {
            services.AddDefaultAWSOptions(_AwsOptions(ambientRegion));
        }

        services.AddHeadlessSms(configure);

        return services.BuildServiceProvider();
    }

    [Fact]
    public void should_resolve_named_sender_without_bulk_and_leave_default_unaffected()
    {
        using var provider = _BuildProvider(static setup =>
        {
            setup.UseAwsSns(_Config("DEFAULT-SENDER"), _AwsOptions());
            setup.AddNamed("otp", static i => i.UseAwsSns(_Config("OTP-SENDER"), _AwsOptions()));
        });

        var monitor = provider.GetRequiredService<IOptionsMonitor<AwsSnsSmsOptions>>();
        monitor.CurrentValue.SenderId.Should().Be("DEFAULT-SENDER");
        monitor.Get("otp").SenderId.Should().Be("OTP-SENDER");

        var named = provider.GetRequiredService<ISmsSenderProvider>().GetSender("otp");
        named.Should().BeOfType<AwsSnsSmsSender>();
        named.Should().NotBeAssignableTo<IBulkSmsSender>();
        provider.GetRequiredKeyedService<ISmsSender>("otp").Should().BeSameAs(named);
        provider.GetRequiredService<ISmsSender>().Should().NotBeSameAs(named);
        provider.GetKeyedService<IBulkSmsSender>("otp").Should().BeNull();
    }

    [Fact]
    public void should_isolate_sns_clients_across_two_named_instances()
    {
        using var provider = _BuildProvider(static setup =>
        {
            setup.UseAwsSns(_Config("DEFAULT-SENDER"), _AwsOptions());
            setup.AddNamed(
                "east",
                static i => i.UseAwsSns(_Config("EAST-SENDER"), _AwsOptions(RegionEndpoint.USEast1))
            );
            setup.AddNamed(
                "west",
                static i => i.UseAwsSns(_Config("WEST-SENDER"), _AwsOptions(RegionEndpoint.EUWest1))
            );
        });

        var eastClient = provider.GetRequiredKeyedService<IAmazonSimpleNotificationService>("east");
        var westClient = provider.GetRequiredKeyedService<IAmazonSimpleNotificationService>("west");
        eastClient.Should().NotBeSameAs(westClient);
        eastClient.Config.RegionEndpoint.SystemName.Should().Be("us-east-1");
        westClient.Config.RegionEndpoint.SystemName.Should().Be("eu-west-1");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void should_resolve_aws_options_precedence_for_named_instance(bool explicitOverride)
    {
        var ambient = explicitOverride ? RegionEndpoint.USEast1 : RegionEndpoint.EUWest1;
        using var provider = _BuildProvider(
            setup =>
            {
                setup.UseAwsSns(_Config("DEFAULT-SENDER"), _AwsOptions());
                setup.AddNamed(
                    "otp",
                    i =>
                    {
                        if (explicitOverride)
                        {
                            i.UseAwsSns(_Config("OTP-SENDER"), _AwsOptions(RegionEndpoint.EUWest1));
                        }
                        else
                        {
                            i.UseAwsSns(_Config("OTP-SENDER"));
                        }
                    }
                );
            },
            ambientRegion: ambient
        );

        var client = provider.GetRequiredKeyedService<IAmazonSimpleNotificationService>("otp");
        client.Config.RegionEndpoint.SystemName.Should().Be("eu-west-1");
        provider.GetRequiredKeyedService<ISmsSender>("otp").Should().BeOfType<AwsSnsSmsSender>();
    }
}
