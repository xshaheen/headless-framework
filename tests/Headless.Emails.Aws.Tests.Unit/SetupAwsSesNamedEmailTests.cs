// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Amazon;
using Amazon.Extensions.NETCore.Setup;
using Amazon.Runtime;
using Amazon.SimpleEmailV2;
using Headless.Emails;
using Headless.Emails.Aws;
using Headless.Emails.Dev;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

public sealed class SetupAwsSesNamedEmailTests
{
    private static AWSOptions _AwsOptions(RegionEndpoint? region = null)
    {
        return new()
        {
            Region = region ?? RegionEndpoint.USEast1,
            Credentials = new BasicAWSCredentials("fake-access-key", "fake-secret-key"),
        };
    }

    private static ServiceProvider _BuildProvider(
        Action<HeadlessEmailsSetupBuilder> configure,
        Action<IServiceCollection>? configureServices = null
    )
    {
        var services = new ServiceCollection();
        services.AddLogging();
        configureServices?.Invoke(services);
        services.AddHeadlessEmails(configure);

        return services.BuildServiceProvider();
    }

    [Fact]
    public void should_resolve_named_aws_sender_alongside_default_noop()
    {
        using var provider = _BuildProvider(static setup =>
        {
            setup.UseNoop();
            setup.AddNamed("ses", static i => i.UseAwsSes(_AwsOptions()));
        });

        provider.GetRequiredService<IEmailSender>().Should().BeOfType<NoopEmailSender>();
        provider.GetRequiredKeyedService<IEmailSender>("ses").Should().BeOfType<AwsSesEmailSender>();
        provider.GetRequiredService<IEmailSenderProvider>().GetSender("ses").Should().BeOfType<AwsSesEmailSender>();
    }

    [Fact]
    public void should_isolate_ses_clients_across_two_named_instances()
    {
        using var provider = _BuildProvider(static setup =>
        {
            setup.UseNoop();
            setup.AddNamed("ses1", static i => i.UseAwsSes(_AwsOptions(RegionEndpoint.USEast1)));
            setup.AddNamed("ses2", static i => i.UseAwsSes(_AwsOptions(RegionEndpoint.EUWest1)));
        });

        var client1 = provider.GetRequiredKeyedService<IAmazonSimpleEmailServiceV2>("ses1");
        var client2 = provider.GetRequiredKeyedService<IAmazonSimpleEmailServiceV2>("ses2");
        client1.Should().NotBeSameAs(client2);
        client1.Config.RegionEndpoint.SystemName.Should().Be("us-east-1");
        client2.Config.RegionEndpoint.SystemName.Should().Be("eu-west-1");
    }

    [Fact]
    public void should_resolve_named_aws_sender_with_null_options_from_ambient_aws_options()
    {
        using var provider = _BuildProvider(
            static setup =>
            {
                setup.UseNoop();
                setup.AddNamed("ses", static i => i.UseAwsSes(null));
            },
            static services => services.AddDefaultAWSOptions(_AwsOptions())
        );

        provider.GetRequiredKeyedService<IEmailSender>("ses").Should().BeOfType<AwsSesEmailSender>();
    }

    [Fact]
    public void should_build_named_ses_client_from_iconfiguration_when_options_null()
    {
        var previousKey = Environment.GetEnvironmentVariable("AWS_ACCESS_KEY_ID");
        var previousSecret = Environment.GetEnvironmentVariable("AWS_SECRET_ACCESS_KEY");
        Environment.SetEnvironmentVariable("AWS_ACCESS_KEY_ID", "fake-access-key");
        Environment.SetEnvironmentVariable("AWS_SECRET_ACCESS_KEY", "fake-secret-key");

        try
        {
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(
                    new Dictionary<string, string?>(StringComparer.Ordinal) { ["AWS:Region"] = "eu-west-1" }
                )
                .Build();
            using var provider = _BuildProvider(
                static setup =>
                {
                    setup.UseNoop();
                    setup.AddNamed("ses", static i => i.UseAwsSes(null));
                },
                services => services.AddSingleton<IConfiguration>(configuration)
            );

            var client = provider.GetRequiredKeyedService<IAmazonSimpleEmailServiceV2>("ses");
            client.Config.RegionEndpoint.SystemName.Should().Be("eu-west-1");
        }
        finally
        {
            Environment.SetEnvironmentVariable("AWS_ACCESS_KEY_ID", previousKey);
            Environment.SetEnvironmentVariable("AWS_SECRET_ACCESS_KEY", previousSecret);
        }
    }
}
