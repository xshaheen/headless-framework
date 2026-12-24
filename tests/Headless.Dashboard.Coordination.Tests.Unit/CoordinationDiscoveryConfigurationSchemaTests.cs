// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using Headless.Dashboard;
using Headless.Dashboard.Coordination;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NJsonSchema;

namespace Tests;

public sealed class CoordinationDiscoveryConfigurationSchemaTests
{
    private static readonly string _RepoRoot = _FindRepoRoot();

    [Fact]
    public async Task should_validate_coordination_discovery_schema_contents_defaults_and_payloads()
    {
        CoordinationDiscoveryOptions.SectionPath.Should().Be("Headless:Dashboard:Coordination");

        var schemaPath = Path.Combine(_RepoRoot, "src", "Headless.Dashboard.Coordination", "ConfigurationSchema.json");
        File.Exists(schemaPath).Should().BeTrue();

        var schemaJson = await File.ReadAllTextAsync(schemaPath, TestContext.Current.CancellationToken);
        using var doc = JsonDocument.Parse(schemaJson);

        var props = doc
            .RootElement.GetProperty("properties")
            .GetProperty("Headless")
            .GetProperty("properties")
            .GetProperty("Dashboard")
            .GetProperty("properties")
            .GetProperty("Coordination")
            .GetProperty("properties");

        props.GetProperty("EndpointKey").GetProperty("default").GetString().Should().Be("headless.dashboard");

        foreach (var property in props.EnumerateObject())
        {
            property.Value.GetProperty("description").GetString().Should().NotBeNullOrWhiteSpace();
        }

        var schema = await JsonSchema.FromJsonAsync(schemaJson, TestContext.Current.CancellationToken);

        schema
            .Validate(
                """
                {
                  "Headless": {
                    "Dashboard": {
                      "Coordination": {
                        "AdvertisedAddress": "https://node-a.internal:5001",
                        "EndpointKey": "headless.dashboard"
                      }
                    }
                  }
                }
                """
            )
            .Should()
            .BeEmpty();

        schema
            .Validate("""{ "Headless": { "Dashboard": { "Coordination": { "EndpointKeyy": "x" } } } }""")
            .Should()
            .NotBeEmpty();
    }

    [Fact]
    public void should_bind_coordination_discovery_from_canonical_section_and_report_key_on_validation_error()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Dashboard:Coordination:AdvertisedAddress"] = "https://node-a.internal:5001",
                    ["Headless:Dashboard:Coordination:EndpointKey"] = "ops.dashboard",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(config);
        services.AddHeadlessDashboard(d => d.WithNoAuth().UseCoordinationDiscovery());

        using (var provider = services.BuildServiceProvider())
        {
            var options = provider.GetRequiredService<IOptions<CoordinationDiscoveryOptions>>().Value;
            options.AdvertisedAddress.Should().Be("https://node-a.internal:5001");
            options.EndpointKey.Should().Be("ops.dashboard");
        }

        var invalidServices = new ServiceCollection();
        invalidServices.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        invalidServices.AddHeadlessDashboard(d => d.WithNoAuth().UseCoordinationDiscovery());

        using var invalidProvider = invalidServices.BuildServiceProvider();
        var act = () => invalidProvider.GetRequiredService<IOptions<CoordinationDiscoveryOptions>>().Value;
        act.Should()
            .Throw<OptionsValidationException>()
            .WithMessage("*Headless:Dashboard:Coordination:AdvertisedAddress*");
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
