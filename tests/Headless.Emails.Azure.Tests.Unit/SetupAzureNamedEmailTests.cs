// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Azure.Communication.Email;
using Azure.Core;
using Headless.Emails;
using Headless.Emails.Azure;
using Headless.Emails.Dev;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Tests;

public sealed class SetupAzureNamedEmailTests
{
    private const string _ConnectionString1 =
        "endpoint=https://res1.communication.azure.com/;accesskey=bm90LWEtcmVhbC1rZXk=";

    private const string _ConnectionString2 =
        "endpoint=https://res2.communication.azure.com/;accesskey=YW5vdGhlci1mYWtlLWtleQ==";

    [Fact]
    public void should_isolate_named_azure_clients_and_options_alongside_default_noop()
    {
        using var provider = _BuildProvider(static setup =>
        {
            setup.UseNoop();
            setup.AddNamed("acs1", static i => i.UseAzure(static o => o.ConnectionString = _ConnectionString1));
            setup.AddNamed("acs2", static i => i.UseAzure(static o => o.ConnectionString = _ConnectionString2));
        });

        provider.GetRequiredService<IEmailSender>().Should().BeOfType<NoopEmailSender>();
        provider.GetRequiredKeyedService<IEmailSender>("acs1").Should().BeOfType<AzureCommunicationEmailSender>();
        provider
            .GetRequiredService<IEmailSenderProvider>()
            .GetSender("acs1")
            .Should()
            .BeOfType<AzureCommunicationEmailSender>();

        var client1 = provider.GetRequiredKeyedService<EmailClient>("acs1");
        var client2 = provider.GetRequiredKeyedService<EmailClient>("acs2");
        client1.Should().NotBeSameAs(client2);

        var monitor = provider.GetRequiredService<IOptionsMonitor<AzureCommunicationEmailOptions>>();
        monitor.Get("acs1").ConnectionString.Should().Be(_ConnectionString1);
        monitor.Get("acs2").ConnectionString.Should().Be(_ConnectionString2);
    }

    [Theory]
    [InlineData("config")]
    [InlineData("factory")]
    [InlineData("access-key")]
    [InlineData("token-credential")]
    public void should_resolve_named_azure_for_all_overloads_and_auth_modes(string mode)
    {
        using var provider = _BuildProvider(setup =>
        {
            setup.UseNoop();
            setup.AddNamed(
                "acs",
                instance =>
                {
                    _ = mode switch
                    {
                        "config" => instance.UseAzure(
                            new ConfigurationBuilder()
                                .AddInMemoryCollection(
                                    new Dictionary<string, string?>(StringComparer.Ordinal)
                                    {
                                        ["ConnectionString"] = _ConnectionString1,
                                    }
                                )
                                .Build()
                        ),
                        "factory" => instance.UseAzure(static (o, _) => o.ConnectionString = _ConnectionString2),
                        "access-key" => instance.UseAzure(static o =>
                        {
                            o.Endpoint = new Uri("https://res.communication.azure.com/");
                            o.AccessKey = Convert.ToBase64String("not-a-real-key"u8);
                        }),
                        "token-credential" => instance.UseAzure(static o =>
                        {
                            o.Endpoint = new Uri("https://res.communication.azure.com/");
                            o.TokenCredential = Substitute.For<TokenCredential>();
                        }),
                        _ => throw new ArgumentOutOfRangeException(nameof(mode)),
                    };
                }
            );
        });

        provider.GetRequiredKeyedService<IEmailSender>("acs").Should().BeOfType<AzureCommunicationEmailSender>();
    }

    private static ServiceProvider _BuildProvider(Action<HeadlessEmailsSetupBuilder> configure)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessEmails(configure);

        return services.BuildServiceProvider();
    }
}
