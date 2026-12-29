// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Amazon;
using Amazon.Extensions.NETCore.Setup;
using Amazon.Runtime;
using Amazon.SimpleEmailV2;
using Amazon.SimpleEmailV2.Model;
using Headless.Emails;
using Headless.Emails.Aws;
using Headless.Emails.Dev;
using Headless.Testing.Tests;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Tests;

public sealed class SetupAwsSesNamedEmailTests : TestBase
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
    public async Task should_send_each_sender_its_own_configuration_set_name()
    {
        var names = new List<string?>();
        var ses = Substitute.For<IAmazonSimpleEmailServiceV2>();
        ses.SendEmailAsync(
                Arg.Do<SendEmailRequest>(r => names.Add(r.ConfigurationSetName)),
                Arg.Any<CancellationToken>()
            )
            .Returns(new SendEmailResponse { HttpStatusCode = System.Net.HttpStatusCode.OK, MessageId = "m-1" });

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessEmails(static setup =>
        {
            setup.UseAwsSes(_AwsOptions(), "default-set");
            setup.AddNamed("marketing", static i => i.UseAwsSes(_AwsOptions(), "marketing-set"));
            setup.AddNamed("plain", static i => i.UseAwsSes(_AwsOptions()));
        });
        services.AddSingleton(ses);
        services.AddKeyedSingleton("marketing", ses);
        services.AddKeyedSingleton("plain", ses);
        await using var provider = services.BuildServiceProvider();

        _ = await provider.GetRequiredService<IEmailSender>().SendAsync(_Request(), AbortToken);
        _ = await provider.GetRequiredKeyedService<IEmailSender>("marketing").SendAsync(_Request(), AbortToken);
        _ = await provider.GetRequiredKeyedService<IEmailSender>("plain").SendAsync(_Request(), AbortToken);

        names.Should().Equal("default-set", "marketing-set", null);
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    public void should_refuse_a_blank_configuration_set_name_at_registration(string name)
    {
        var useDefault = () => _BuildProvider(setup => setup.UseAwsSes(_AwsOptions(), name));
        var useNamed = () =>
            _BuildProvider(setup =>
            {
                setup.UseNoop();
                setup.AddNamed("ses", i => i.UseAwsSes(_AwsOptions(), name));
            });

        useDefault.Should().Throw<ArgumentException>().WithParameterName("configurationSetName");
        useNamed.Should().Throw<ArgumentException>().WithParameterName("configurationSetName");
    }

    private static SendSingleEmailRequest _Request()
    {
        return new()
        {
            From = "from@example.com",
            Destination = new EmailRequestDestination { ToAddresses = [new EmailRequestAddress("to@example.com")] },
            Subject = "subject",
            MessageText = "body",
        };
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
