// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Emails;
using Headless.Emails.Aws;
using Headless.Emails.Aws.Testing;
using Headless.Emails.Aws.Tracking;
using Headless.Testing.Tests;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NJsonSchema;

namespace Tests;

public sealed class SetupSesWebhooksTests : TestBase
{
    private const string _TopicArn = "arn:aws:sns:eu-west-1:123456789012:ses-events";

    [Fact]
    public void should_bind_options_through_every_overload()
    {
        var configuration = _Configuration(_TopicArn);
        var section = configuration.GetSection(SesWebhookOptions.SectionPath);

        _TopicsOf(services => services.AddHeadlessSesWebhooks(), configuration).Should().Equal(_TopicArn);
        _TopicsOf(services => services.AddHeadlessSesWebhooks(section)).Should().Equal(_TopicArn);
        _TopicsOf(services => services.AddHeadlessSesWebhooks(o => o.TopicArns = [_TopicArn]))
            .Should()
            .Equal(_TopicArn);
        _TopicsOf(
                services =>
                    services.AddHeadlessSesWebhooks(
                        (o, sp) => o.TopicArns = [sp.GetRequiredService<IConfiguration>()["Topic"]!]
                    ),
                new ConfigurationBuilder()
                    .AddInMemoryCollection(
                        new Dictionary<string, string?>(StringComparer.Ordinal) { ["Topic"] = _TopicArn }
                    )
                    .Build()
            )
            .Should()
            .Equal(_TopicArn);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("ses-events")]
    [InlineData("arn:aws:sqs:eu-west-1:123456789012:ses-events")]
    [InlineData("arn:aws:sns::123456789012:ses-events")]
    [InlineData("arn:aws:sns:EU-WEST-1:123456789012:ses-events")]
    [InlineData("arn:aws:sns:eu-west-1:123456789012:*")]
    [InlineData("arn:aws:sns:eu-west-1:123456789012:ses-events.fifo")]
    [InlineData("arn:aws:sns:eu-west-1:123456789012:ses-events ")]
    [InlineData("arn:aws:sns:eu-west-1:123456789012:ses-events\n")]
    [InlineData("arn:aws:sns:eu-west-1:123456789012:ses-events:0f0f0f0f-0000-0000-0000-000000000000")]
    public void should_refuse_options_without_an_sns_topic_arn(string? topicArn)
    {
        var act = () =>
            _TopicsOf(services =>
                services.AddHeadlessSesWebhooks(o =>
                {
                    if (topicArn is not null)
                    {
                        o.TopicArns = [topicArn];
                    }
                })
            );

        act.Should().Throw<OptionsValidationException>();
    }

    [Fact]
    public void should_not_follow_redirects()
    {
        using var provider = _BuildProvider(services =>
            services.AddHeadlessSesWebhooks(o => o.TopicArns = [_TopicArn])
        );

        var handler = provider
            .GetRequiredService<IHttpMessageHandlerFactory>()
            .CreateHandler(SesWebhookVerifier.HttpClientName);

        while (handler is DelegatingHandler { InnerHandler: { } inner })
        {
            handler = inner;
        }

        handler.Should().BeOfType<SocketsHttpHandler>().Which.AllowAutoRedirect.Should().BeFalse();
    }

    [Fact]
    public async Task should_verify_and_confirm_signed_test_messages_without_the_network()
    {
        using var signer = new SesWebhookTestSigner(_TopicArn);
        await using var provider = _BuildSignedProvider(signer);
        var verifier = provider.GetRequiredService<SesWebhookVerifier>();

        var notification = await verifier.VerifyAsync(
            signer.SignNotification(
                """{ "eventType": "Complaint", "mail": { "messageId": "ses-1" } }""",
                "a subject",
                "message-1"
            ),
            AbortToken
        );
        var confirmation = await verifier.VerifyAsync(signer.SignSubscriptionConfirmation(), AbortToken);

        notification.Message!.Notification!.EventType.Should().Be(EmailEventTypes.Complaint);
        notification.Message.MessageId.Should().Be("message-1");
        signer.ConfirmationCount.Should().Be(0);
        (await verifier.ConfirmSubscriptionAsync(confirmation.Message!, AbortToken)).Should().BeTrue();
        signer.ConfirmationCount.Should().Be(1);
    }

    [Fact]
    public async Task should_not_trust_a_second_signer()
    {
        using var trusted = new SesWebhookTestSigner(_TopicArn);
        using var stranger = new SesWebhookTestSigner(_TopicArn);
        await using var provider = _BuildSignedProvider(trusted);

        var result = await provider
            .GetRequiredService<SesWebhookVerifier>()
            .VerifyAsync(stranger.SignNotification("{}"), AbortToken);

        // The trusted handler does not serve the stranger's certificate.
        result.Status.Should().Be(SesWebhookStatus.CertificateUnavailable);
    }

    [Fact]
    public async Task should_describe_the_options_in_the_configuration_schema()
    {
        var path = Path.Combine(_FindRepoRoot(), "src", "Headless.Emails.Aws", "ConfigurationSchema.json");
        var schema = await JsonSchema.FromJsonAsync(await File.ReadAllTextAsync(path, AbortToken), AbortToken);

        schema.Validate(_Settings("TopicArns")).Should().BeEmpty();
        schema.Validate(_Settings("TopicArn")).Should().NotBeEmpty();

        static string _Settings(string property) =>
            $$"""{ "Headless": { "Emails": { "AwsSesWebhook": { "{{property}}": ["{{_TopicArn}}"] } } } }""";
    }

    private static ServiceProvider _BuildSignedProvider(SesWebhookTestSigner signer)
    {
        return _BuildProvider(services =>
        {
            services.AddHeadlessSesWebhooks(o => o.TopicArns = [signer.TopicArn]);
            services
                .AddHttpClient(SesWebhookVerifier.HttpClientName)
                .ConfigurePrimaryHttpMessageHandler(signer.CreateHttpMessageHandler);
        });
    }

    private static List<string> _TopicsOf(Action<IServiceCollection> register, IConfiguration? configuration = null)
    {
        using var provider = _BuildProvider(register, configuration);
        provider.GetRequiredService<SesWebhookVerifier>().Should().NotBeNull();

        return provider.GetRequiredService<IOptions<SesWebhookOptions>>().Value.TopicArns;
    }

    private static ServiceProvider _BuildProvider(
        Action<IServiceCollection> register,
        IConfiguration? configuration = null
    )
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(configuration ?? new ConfigurationBuilder().Build());
        register(services);

        return services.BuildServiceProvider();
    }

    private static IConfigurationRoot _Configuration(string topicArn)
    {
        return new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    [$"{SesWebhookOptions.SectionPath}:TopicArns:0"] = topicArn,
                }
            )
            .Build();
    }

    private static string _FindRepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);

        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "headless-framework.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new DirectoryNotFoundException("The repository root was not found.");
    }
}
