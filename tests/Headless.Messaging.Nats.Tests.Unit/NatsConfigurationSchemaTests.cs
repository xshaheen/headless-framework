// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using Headless.Messaging;
using Headless.Messaging.Nats;
using Headless.Testing.Tests;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NJsonSchema;

namespace Tests;

public sealed class NatsConfigurationSchemaTests : TestBase
{
    [Fact]
    public async Task should_validate_nats_schema_contents_defaults_and_payloads()
    {
        NatsMessagingOptions.SectionPath.Should().Be("Headless:Messaging:Nats");

        var schemaPath = Path.Combine(_FindRepoRoot(), "src", "Headless.Messaging.Nats", "ConfigurationSchema.json");
        File.Exists(schemaPath).Should().BeTrue();

        var schemaJson = await File.ReadAllTextAsync(schemaPath, AbortToken);
        using var doc = JsonDocument.Parse(schemaJson);

        var props = doc
            .RootElement.GetProperty("properties")
            .GetProperty("Headless")
            .GetProperty("properties")
            .GetProperty("Messaging")
            .GetProperty("properties")
            .GetProperty("Nats")
            .GetProperty("properties");

        props.TryGetProperty("Streams", out _).Should().BeFalse();
        props.TryGetProperty("ConfigureConnection", out _).Should().BeFalse();
        props.TryGetProperty("StreamOptions", out _).Should().BeFalse();
        props.TryGetProperty("ConsumerOptions", out _).Should().BeFalse();
        props.TryGetProperty("CustomHeadersBuilder", out _).Should().BeFalse();

        props.GetProperty("Servers").GetProperty("default").GetString().Should().Be("nats://127.0.0.1:4222");
        props.GetProperty("ConnectionPoolSize").GetProperty("default").GetInt32().Should().Be(1);
        props.GetProperty("MaxConsecutiveConsumeFailures").GetProperty("default").GetInt32().Should().Be(10);
        props.GetProperty("DefaultStreamMaxAge").GetProperty("default").GetString().Should().Be("7.00:00:00");
        props.GetProperty("DefaultDuplicateWindow").GetProperty("default").GetString().Should().Be("00:02:00");
        props.GetProperty("StreamCreateTimeout").GetProperty("default").GetString().Should().Be("00:00:30");

        foreach (var property in props.EnumerateObject())
        {
            property.Value.GetProperty("description").GetString().Should().NotBeNullOrWhiteSpace();
        }

        var schema = await JsonSchema.FromJsonAsync(schemaJson, AbortToken);

        schema
            .Validate(
                """
                {
                  "Headless": {
                    "Messaging": {
                      "Nats": {
                        "Servers": "nats://nats.internal:4222",
                        "ConnectionPoolSize": 4,
                        "DefaultStreamMaxAge": "3.00:00:00"
                      }
                    }
                  }
                }
                """
            )
            .Should()
            .BeEmpty();

        schema
            .Validate("""{ "Headless": { "Messaging": { "Nats": { "Serverss": "nats://localhost:4222" } } } }""")
            .Should()
            .NotBeEmpty();

        schema
            .Validate("""{ "Headless": { "Messaging": { "Nats": { "StreamCreateTimeout": "not-a-timespan" } } } }""")
            .Should()
            .NotBeEmpty();
    }

    [Fact]
    public async Task should_bind_nats_options_preserve_bare_di_and_report_key_aware_validation_errors_with_parameterless_overload()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Messaging:Nats:Servers"] = "nats://nats.internal:4222",
                    ["Headless:Messaging:Nats:ConnectionPoolSize"] = "4",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddHeadlessMessaging(setup => setup.UseNats());

        await using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptions<NatsMessagingOptions>>().Value;

        options.Servers.Should().Be("nats://nats.internal:4222");
        options.ConnectionPoolSize.Should().Be(4);

        // Bare DI without IConfiguration must still resolve defaults cleanly.
        var bareServices = new ServiceCollection();
        bareServices.AddLogging();
        bareServices.AddHeadlessMessaging(setup => setup.UseNats());

        await using var bareProvider = bareServices.BuildServiceProvider();
        bareProvider
            .GetRequiredService<IOptions<NatsMessagingOptions>>()
            .Value.Servers.Should()
            .Be("nats://127.0.0.1:4222");

        var invalidConfiguration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Messaging:Nats:ConnectionPoolSize"] = "0",
                }
            )
            .Build();

        var invalidServices = new ServiceCollection();
        invalidServices.AddLogging();
        invalidServices.AddSingleton<IConfiguration>(invalidConfiguration);
        invalidServices.AddHeadlessMessaging(setup => setup.UseNats());

        await using var invalidProvider = invalidServices.BuildServiceProvider();
        var act = () => invalidProvider.GetRequiredService<IOptions<NatsMessagingOptions>>().Value;

        act.Should().Throw<OptionsValidationException>().WithMessage("*Headless:Messaging:Nats:ConnectionPoolSize*");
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
