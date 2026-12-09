// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Azure.Communication.Email;
using Azure.Core;
using Headless.Emails;
using Headless.Emails.Azure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

public sealed class SetupAzureEmailTests
{
    private const string _ConnectionString =
        "endpoint=https://my-resource.communication.azure.com/;accesskey=bm90LWEtcmVhbC1rZXk=";

    [Theory]
    [InlineData("connection-string")]
    [InlineData("access-key")]
    [InlineData("token-credential")]
    [InlineData("config")]
    [InlineData("factory")]
    public void should_resolve_azure_sender_and_email_client_for_all_overloads_and_auth_modes(string mode)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessEmails(setup =>
        {
            _ = mode switch
            {
                "connection-string" => setup.UseAzure(static o => o.ConnectionString = _ConnectionString),
                "access-key" => setup.UseAzure(static o =>
                {
                    o.Endpoint = new Uri("https://my-resource.communication.azure.com/");
                    o.AccessKey = Convert.ToBase64String("not-a-real-key"u8);
                }),
                "token-credential" => setup.UseAzure(static o =>
                {
                    o.Endpoint = new Uri("https://my-resource.communication.azure.com/");
                    o.TokenCredential = Substitute.For<TokenCredential>();
                }),
                "config" => setup.UseAzure(
                    new ConfigurationBuilder()
                        .AddInMemoryCollection(
                            new Dictionary<string, string?>(StringComparer.Ordinal)
                            {
                                ["ConnectionString"] = _ConnectionString,
                            }
                        )
                        .Build()
                ),
                "factory" => setup.UseAzure(static (o, _) => o.ConnectionString = _ConnectionString),
                _ => throw new ArgumentOutOfRangeException(nameof(mode)),
            };
        });
        using var provider = services.BuildServiceProvider();

        provider
            .GetServices<IEmailSender>()
            .Should()
            .ContainSingle()
            .Which.Should()
            .BeOfType<AzureCommunicationEmailSender>();
        provider.GetServices<EmailClient>().Should().ContainSingle();
    }
}
