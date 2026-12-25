// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using Headless.Messaging;
using Headless.Messaging.RabbitMq;
using Headless.Testing.Tests;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NJsonSchema;

namespace Tests;

public sealed class RabbitMqConfigurationSchemaTests : TestBase
{
    [Fact]
    public async Task should_validate_rabbitmq_schema_contents_defaults_and_payloads()
    {
        RabbitMqMessagingOptions.SectionPath.Should().Be("Headless:Messaging:RabbitMq");

        var schemaPath = Path.Combine(
            _FindRepoRoot(),
            "src",
            "Headless.Messaging.RabbitMq",
            "ConfigurationSchema.json"
        );
        File.Exists(schemaPath).Should().BeTrue();

        var schemaJson = await File.ReadAllTextAsync(schemaPath, AbortToken);
        using var doc = JsonDocument.Parse(schemaJson);

        var props = doc
            .RootElement.GetProperty("properties")
            .GetProperty("Headless")
            .GetProperty("properties")
            .GetProperty("Messaging")
            .GetProperty("properties")
            .GetProperty("RabbitMq")
            .GetProperty("properties");

        props.TryGetProperty("CustomHeadersBuilder", out _).Should().BeFalse();
        props.TryGetProperty("ConnectionFactoryOptions", out _).Should().BeFalse();
        props.TryGetProperty("BasicQosOptions", out _).Should().BeFalse();

        props.GetProperty("HostName").GetProperty("default").GetString().Should().Be("localhost");
        props.GetProperty("VirtualHost").GetProperty("default").GetString().Should().Be("/");
        props
            .GetProperty("ExchangeName")
            .GetProperty("default")
            .GetString()
            .Should()
            .Be(RabbitMqMessagingOptions.DefaultExchangeName);
        props.GetProperty("PublishConfirms").GetProperty("default").GetBoolean().Should().BeTrue();
        props.GetProperty("ChannelPoolSize").GetProperty("default").GetInt32().Should().Be(15);
        props.GetProperty("Port").GetProperty("default").GetInt32().Should().Be(-1);

        var queueArgsProps = props.GetProperty("QueueArguments").GetProperty("properties");
        queueArgsProps.GetProperty("MessageLifetime").GetProperty("default").GetString().Should().Be("10.00:00:00");
        queueArgsProps.GetProperty("EnableDeadLettering").GetProperty("default").GetBoolean().Should().BeFalse();

        foreach (var property in props.EnumerateObject())
        {
            property.Value.GetProperty("description").GetString().Should().NotBeNullOrWhiteSpace();
        }

        foreach (var property in queueArgsProps.EnumerateObject())
        {
            property.Value.GetProperty("description").GetString().Should().NotBeNullOrWhiteSpace();
        }

        var schema = await JsonSchema.FromJsonAsync(schemaJson, AbortToken);

        // Default section
        schema
            .Validate(
                """
                {
                  "Headless": {
                    "Messaging": {
                      "RabbitMq": {
                        "HostName": "rabbit.internal",
                        "UserName": "app_user",
                        "Password": "app_password",
                        "Port": 5672,
                        "QueueArguments": {
                          "QueueType": "quorum",
                          "EnableDeadLettering": true,
                          "DeliveryLimit": 10
                        }
                      }
                    }
                  }
                }
                """
            )
            .Should()
            .BeEmpty();

        // Named transport sub-section
        schema
            .Validate(
                """
                {
                  "Headless": {
                    "Messaging": {
                      "RabbitMq": {
                        "partner": {
                          "HostName": "rabbit.partner",
                          "UserName": "partner_user",
                          "Password": "partner_password"
                        }
                      }
                    }
                  }
                }
                """
            )
            .Should()
            .BeEmpty();

        // Unknown scalar typo under default section must fail
        schema
            .Validate("""{ "Headless": { "Messaging": { "RabbitMq": { "Portt": 5672 } } } }""")
            .Should()
            .NotBeEmpty();

        // Unknown key inside named transport sub-section must fail
        schema
            .Validate("""{ "Headless": { "Messaging": { "RabbitMq": { "partner": { "Portt": 5672 } } } } }""")
            .Should()
            .NotBeEmpty();

        // Invalid scalar type must fail
        schema
            .Validate("""{ "Headless": { "Messaging": { "RabbitMq": { "Port": "not-a-port" } } } }""")
            .Should()
            .NotBeEmpty();
    }

    [Fact]
    public async Task should_bind_default_and_named_rabbitmq_transports_in_isolation_and_report_key_aware_errors()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Messaging:RabbitMq:HostName"] = "rabbit-default",
                    ["Headless:Messaging:RabbitMq:UserName"] = "default_user",
                    ["Headless:Messaging:RabbitMq:Password"] = "default_pass",
                    ["Headless:Messaging:RabbitMq:ExchangeName"] = "custom.default.exchange",
                    ["Headless:Messaging:RabbitMq:partner:HostName"] = "rabbit-partner",
                    ["Headless:Messaging:RabbitMq:partner:UserName"] = "partner_user",
                    ["Headless:Messaging:RabbitMq:partner:Password"] = "partner_pass",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddHeadlessMessaging(setup =>
        {
            setup.UseRabbitMq();
            setup.AddTransport("partner").UseRabbitMq();
        });

        await using var provider = services.BuildServiceProvider();
        var monitor = provider.GetRequiredService<IOptionsMonitor<RabbitMqMessagingOptions>>();

        monitor.CurrentValue.HostName.Should().Be("rabbit-default");
        monitor.CurrentValue.ExchangeName.Should().Be("custom.default.exchange");

        var partnerOptions = monitor.Get("Headless.Messaging.Transport.partner");
        partnerOptions.HostName.Should().Be("rabbit-partner");
        // Named transport must not inherit default section settings.
        partnerOptions.ExchangeName.Should().Be(RabbitMqMessagingOptions.DefaultExchangeName);

        // Key-aware validation error on default section
        var invalidDefaultConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Messaging:RabbitMq:UserName"] = "guest",
                    ["Headless:Messaging:RabbitMq:Password"] = "app_pass",
                }
            )
            .Build();

        var invalidDefaultServices = new ServiceCollection();
        invalidDefaultServices.AddLogging();
        invalidDefaultServices.AddSingleton<IConfiguration>(invalidDefaultConfig);
        invalidDefaultServices.AddHeadlessMessaging(setup => setup.UseRabbitMq());

        await using var invalidDefaultProvider = invalidDefaultServices.BuildServiceProvider();
        var defaultAct = () => invalidDefaultProvider.GetRequiredService<IOptions<RabbitMqMessagingOptions>>().Value;

        defaultAct.Should().Throw<OptionsValidationException>().WithMessage("*Headless:Messaging:RabbitMq:UserName*");

        // Key-aware validation error on named transport sub-section
        var invalidNamedConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Messaging:RabbitMq:HostName"] = "rabbit-default",
                    ["Headless:Messaging:RabbitMq:UserName"] = "default_user",
                    ["Headless:Messaging:RabbitMq:Password"] = "default_pass",
                    ["Headless:Messaging:RabbitMq:partner:UserName"] = "guest",
                    ["Headless:Messaging:RabbitMq:partner:Password"] = "partner_pass",
                }
            )
            .Build();

        var invalidNamedServices = new ServiceCollection();
        invalidNamedServices.AddLogging();
        invalidNamedServices.AddSingleton<IConfiguration>(invalidNamedConfig);
        invalidNamedServices.AddHeadlessMessaging(setup =>
        {
            setup.UseRabbitMq();
            setup.AddTransport("partner").UseRabbitMq();
        });

        await using var invalidNamedProvider = invalidNamedServices.BuildServiceProvider();
        var namedAct = () =>
            invalidNamedProvider
                .GetRequiredService<IOptionsMonitor<RabbitMqMessagingOptions>>()
                .Get("Headless.Messaging.Transport.partner");

        namedAct
            .Should()
            .Throw<OptionsValidationException>()
            .WithMessage("*Headless:Messaging:RabbitMq:partner:UserName*");
    }

    private static string _FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "headless-framework.slnx")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException($"Could not locate repository root above '{AppContext.BaseDirectory}'.");
    }
}
