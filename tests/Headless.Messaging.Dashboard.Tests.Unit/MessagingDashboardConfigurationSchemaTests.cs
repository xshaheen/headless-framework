// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using Headless.Dashboard;
using Headless.Messaging;
using Headless.Messaging.Dashboard;
using Headless.Testing.Tests;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NJsonSchema;

namespace Tests;

public sealed class MessagingDashboardConfigurationSchemaTests : TestBase
{
    [Fact]
    public async Task should_validate_messaging_dashboard_schema_contents_defaults_and_payloads()
    {
        MessagingDashboardOptions.SectionPath.Should().Be("Headless:Messaging:Dashboard");

        var schemaPath = Path.Combine(
            _FindRepoRoot(),
            "src",
            "Headless.Messaging.Dashboard",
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
            .GetProperty("Dashboard")
            .GetProperty("properties");

        // NodeName defaults to Environment.MachineName at runtime, so the schema must stay machine-independent.
        props.GetProperty("NodeName").TryGetProperty("default", out _).Should().BeFalse();

        props.GetProperty("ChangeOverlapWindow").GetProperty("default").GetString().Should().Be("00:00:05");
        props.GetProperty("ChangePageSize").GetProperty("default").GetInt32().Should().Be(200);
        props.GetProperty("StoreTimeout").GetProperty("default").GetString().Should().Be("00:00:01.5000000");
        props.GetProperty("SearchTimeout").GetProperty("default").GetString().Should().Be("00:00:10");
        props.GetProperty("TraceLimit").GetProperty("default").GetInt32().Should().Be(500);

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
                      "Dashboard": {
                        "ViewPolicy": "MessagingViewers",
                        "OperatePolicy": "MessagingOperators",
                        "PayloadPolicy": "MessagingPayloads",
                        "NodeName": "orders-api-1",
                        "ChangePageSize": 250,
                        "TraceLimit": 1000
                      }
                    }
                  }
                }
                """
            )
            .Should()
            .BeEmpty();

        schema
            .Validate("""{ "Headless": { "Messaging": { "Dashboard": { "TraceLimitt": 500 } } } }""")
            .Should()
            .NotBeEmpty();

        schema
            .Validate("""{ "Headless": { "Messaging": { "Dashboard": { "StoreTimeout": "not-a-timespan" } } } }""")
            .Should()
            .NotBeEmpty();

        schema
            .Validate("""{ "Headless": { "Messaging": { "Dashboard": { "TraceLimit": "five-hundred" } } } }""")
            .Should()
            .NotBeEmpty();
    }

    [Fact]
    public async Task should_bind_dashboard_options_and_report_key_aware_validation_errors_with_parameterless_overloads()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Messaging:Dashboard:ViewPolicy"] = "MessagingViewers",
                    ["Headless:Messaging:Dashboard:PayloadPolicy"] = "MessagingPayloads",
                    ["Headless:Messaging:Dashboard:NodeName"] = "orders-api-1",
                    ["Headless:Messaging:Dashboard:TraceLimit"] = "750",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddHeadlessMessaging(setup =>
        {
            setup.UseInMemory();
            setup.UseInMemoryStorage();
        });
        services.AddHeadlessDashboard(dashboard => dashboard.WithNoAuth().AddMessaging());

        await using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptions<MessagingDashboardOptions>>().Value;

        options.ViewPolicy.Should().Be("MessagingViewers");
        options.PayloadPolicy.Should().Be("MessagingPayloads");
        options.NodeName.Should().Be("orders-api-1");
        options.TraceLimit.Should().Be(750);

        // Bare DI without IConfiguration must still resolve defaults (including Environment.MachineName).
        var bareServices = new ServiceCollection();
        bareServices.AddLogging();
        bareServices.AddHeadlessMessaging(setup =>
        {
            setup.UseInMemory();
            setup.UseInMemoryStorage();
        });
        bareServices.AddHeadlessDashboard(dashboard => dashboard.WithNoAuth().AddMessaging());

        await using var bareProvider = bareServices.BuildServiceProvider();
        bareProvider
            .GetRequiredService<IOptions<MessagingDashboardOptions>>()
            .Value.NodeName.Should()
            .Be(Environment.MachineName);

        // Standalone parameterless overload binds Headless:Messaging:Dashboard and supports bare DI.
        var standaloneValidServices = new ServiceCollection();
        standaloneValidServices.AddLogging();
        standaloneValidServices.AddSingleton<IConfiguration>(configuration);
        standaloneValidServices.AddHeadlessDashboard(dashboard => dashboard.WithNoAuth().AddMessagingStandalone());

        await using var standaloneValidProvider = standaloneValidServices.BuildServiceProvider();
        var standaloneOptions = standaloneValidProvider.GetRequiredService<IOptions<MessagingDashboardOptions>>().Value;
        standaloneOptions.NodeName.Should().Be("orders-api-1");
        standaloneOptions.TraceLimit.Should().Be(750);

        var bareStandaloneServices = new ServiceCollection();
        bareStandaloneServices.AddLogging();
        bareStandaloneServices.AddHeadlessDashboard(dashboard => dashboard.WithNoAuth().AddMessagingStandalone());

        await using var bareStandaloneProvider = bareStandaloneServices.BuildServiceProvider();
        bareStandaloneProvider
            .GetRequiredService<IOptions<MessagingDashboardOptions>>()
            .Value.NodeName.Should()
            .Be(Environment.MachineName);

        // Standalone parameterless overload reports key-aware errors for invalid values (including empty/whitespace NodeName).
        var invalidConfiguration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Messaging:Dashboard:NodeName"] = "invalid~node",
                    ["Headless:Messaging:Dashboard:TraceLimit"] = "0",
                }
            )
            .Build();

        var standaloneServices = new ServiceCollection();
        standaloneServices.AddLogging();
        standaloneServices.AddSingleton<IConfiguration>(invalidConfiguration);
        standaloneServices.AddHeadlessDashboard(dashboard => dashboard.WithNoAuth().AddMessagingStandalone());

        await using var standaloneProvider = standaloneServices.BuildServiceProvider();
        var act = () => standaloneProvider.GetRequiredService<IOptions<MessagingDashboardOptions>>().Value;

        act.Should()
            .Throw<OptionsValidationException>()
            .WithMessage("*Headless:Messaging:Dashboard:NodeName*")
            .WithMessage("*Headless:Messaging:Dashboard:TraceLimit*");

        foreach (var blankNodeName in new[] { "", "   " })
        {
            var blankConfig = new ConfigurationBuilder()
                .AddInMemoryCollection(
                    new Dictionary<string, string?>(StringComparer.Ordinal)
                    {
                        ["Headless:Messaging:Dashboard:NodeName"] = blankNodeName,
                    }
                )
                .Build();
            var blankServices = new ServiceCollection();
            blankServices.AddLogging();
            blankServices.AddSingleton<IConfiguration>(blankConfig);
            blankServices.AddHeadlessDashboard(dashboard => dashboard.WithNoAuth().AddMessagingStandalone());

            await using var blankProvider = blankServices.BuildServiceProvider();
            var blankAct = () => blankProvider.GetRequiredService<IOptions<MessagingDashboardOptions>>().Value;

            blankAct
                .Should()
                .Throw<OptionsValidationException>()
                .WithMessage("*Headless:Messaging:Dashboard:NodeName*");
        }

        // Direct construction without DI resolves EffectiveNodeName to Environment.MachineName.
        new MessagingDashboardOptions().EffectiveNodeName.Should().Be(Environment.MachineName);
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
