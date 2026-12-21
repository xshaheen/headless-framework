// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using Headless.Dashboard;
using Headless.Dashboard.Consul;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NJsonSchema;

namespace Tests;

public sealed class ConsulDiscoveryConfigurationSchemaTests
{
    private static readonly string _RepoRoot = _FindRepoRoot();

    [Fact]
    public async Task should_validate_consul_discovery_schema_contents_defaults_and_payloads()
    {
        ConsulDiscoveryOptions.SectionPath.Should().Be("Headless:Dashboard:Consul");

        var schemaPath = Path.Combine(_RepoRoot, "src", "Headless.Dashboard.Consul", "ConfigurationSchema.json");
        File.Exists(schemaPath).Should().BeTrue();

        var schemaJson = await File.ReadAllTextAsync(schemaPath, TestContext.Current.CancellationToken);
        using var doc = JsonDocument.Parse(schemaJson);

        var props = doc
            .RootElement.GetProperty("properties")
            .GetProperty("Headless")
            .GetProperty("properties")
            .GetProperty("Dashboard")
            .GetProperty("properties")
            .GetProperty("Consul")
            .GetProperty("properties");

        props.GetProperty("DiscoveryServerHostName").GetProperty("default").GetString().Should().Be("localhost");
        props.GetProperty("DiscoveryServerPort").GetProperty("default").GetInt32().Should().Be(8500);
        props.GetProperty("CurrentNodePort").GetProperty("default").GetInt32().Should().Be(5000);
        props.GetProperty("Scheme").GetProperty("default").GetString().Should().Be("http");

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
                      "Consul": {
                        "DiscoveryServerHostName": "consul.internal",
                        "DiscoveryServerPort": 8500,
                        "NodeName": "orders-api",
                        "Scheme": "https",
                        "CustomTags": [ "prod" ]
                      }
                    }
                  }
                }
                """
            )
            .Should()
            .BeEmpty();

        schema
            .Validate("""{ "Headless": { "Dashboard": { "Consul": { "Schemee": "https" } } } }""")
            .Should()
            .NotBeEmpty();
    }

    [Fact]
    public void should_bind_consul_discovery_from_canonical_section_and_work_on_bare_di()
    {
        var bareServices = new ServiceCollection();
        bareServices.AddHeadlessDashboard(d => d.WithNoAuth().UseConsulDiscovery());

        using (var bareProvider = bareServices.BuildServiceProvider())
        {
            bareProvider
                .GetRequiredService<IOptions<ConsulDiscoveryOptions>>()
                .Value.DiscoveryServerPort.Should()
                .Be(ConsulDiscoveryOptions.DefaultDiscoveryServerPort);
        }

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Dashboard:Consul:DiscoveryServerHostName"] = "consul.internal",
                    ["Headless:Dashboard:Consul:NodeName"] = "orders-api",
                    ["Headless:Dashboard:Consul:Scheme"] = "https",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(config);
        services.AddHeadlessDashboard(d => d.WithNoAuth().UseConsulDiscovery());

        using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptions<ConsulDiscoveryOptions>>().Value;
        options.DiscoveryServerHostName.Should().Be("consul.internal");
        options.NodeName.Should().Be("orders-api");
        options.Scheme.Should().Be("https");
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
