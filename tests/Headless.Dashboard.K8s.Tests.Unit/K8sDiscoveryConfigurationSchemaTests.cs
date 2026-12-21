// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using Headless.Dashboard;
using Headless.Dashboard.K8s;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NJsonSchema;

namespace Tests;

public sealed class K8sDiscoveryConfigurationSchemaTests
{
    private static readonly string _RepoRoot = _FindRepoRoot();

    [Fact]
    public async Task should_validate_k8s_discovery_schema_contents_defaults_exclusions_and_payloads()
    {
        K8sDiscoveryOptions.SectionPath.Should().Be("Headless:Dashboard:K8s");

        var schemaPath = Path.Combine(_RepoRoot, "src", "Headless.Dashboard.K8s", "ConfigurationSchema.json");
        File.Exists(schemaPath).Should().BeTrue();

        var schemaJson = await File.ReadAllTextAsync(schemaPath, TestContext.Current.CancellationToken);
        using var doc = JsonDocument.Parse(schemaJson);

        var props = doc
            .RootElement.GetProperty("properties")
            .GetProperty("Headless")
            .GetProperty("properties")
            .GetProperty("Dashboard")
            .GetProperty("properties")
            .GetProperty("K8s")
            .GetProperty("properties");

        // Runtime client configuration must be excluded.
        props.TryGetProperty("K8sClientConfig", out _).Should().BeFalse();
        props.GetProperty("ShowOnlyExplicitVisibleNodes").GetProperty("default").GetBoolean().Should().BeTrue();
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
                      "K8s": {
                        "ShowOnlyExplicitVisibleNodes": false,
                        "Scheme": "https"
                      }
                    }
                  }
                }
                """
            )
            .Should()
            .BeEmpty();

        schema
            .Validate("""{ "Headless": { "Dashboard": { "K8s": { "K8sClientConfig": {} } } } }""")
            .Should()
            .NotBeEmpty();

        schema.Validate("""{ "Headless": { "Dashboard": { "K8s": { "Schemee": "https" } } } }""").Should().NotBeEmpty();
    }

    [Fact]
    public void should_bind_k8s_discovery_from_canonical_section_and_work_on_bare_di()
    {
        var bareServices = new ServiceCollection();
        bareServices.AddHeadlessDashboard(d => d.WithNoAuth().UseK8sDiscovery());

        using (var bareProvider = bareServices.BuildServiceProvider())
        {
            bareProvider.GetRequiredService<IOptions<K8sDiscoveryOptions>>().Value.Scheme.Should().Be("http");
        }

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Dashboard:K8s:ShowOnlyExplicitVisibleNodes"] = "false",
                    ["Headless:Dashboard:K8s:Scheme"] = "https",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(config);
        services.AddHeadlessDashboard(d => d.WithNoAuth().UseK8sDiscovery());

        using (var provider = services.BuildServiceProvider())
        {
            var options = provider.GetRequiredService<IOptions<K8sDiscoveryOptions>>().Value;
            options.ShowOnlyExplicitVisibleNodes.Should().BeFalse();
            options.Scheme.Should().Be("https");
        }

        var invalidConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Dashboard:K8s:ShowOnlyExplicitVisibleNodes"] = "not-a-bool",
                }
            )
            .Build();

        var invalidServices = new ServiceCollection();
        invalidServices.AddSingleton<IConfiguration>(invalidConfig);
        invalidServices.AddHeadlessDashboard(d => d.WithNoAuth().UseK8sDiscovery());

        using var invalidProvider = invalidServices.BuildServiceProvider();
        var act = () => invalidProvider.GetRequiredService<IOptions<K8sDiscoveryOptions>>().Value;
        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage("*Headless:Dashboard:K8s:ShowOnlyExplicitVisibleNodes*");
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
