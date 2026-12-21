// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using Headless.Cluster;
using Headless.Dashboard;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NJsonSchema;

namespace Tests;

public sealed class ClusterDashboardConfigurationSchemaTests
{
    private static readonly string _RepoRoot = _FindRepoRoot();

    [Fact]
    public async Task should_validate_cluster_dashboard_schema_contents_defaults_and_payloads()
    {
        ClusterDashboardOptions.SectionPath.Should().Be("Headless:Cluster:Dashboard");

        var schemaPath = Path.Combine(_RepoRoot, "src", "Headless.Cluster.Dashboard", "ConfigurationSchema.json");
        File.Exists(schemaPath).Should().BeTrue();

        var schemaJson = await File.ReadAllTextAsync(schemaPath, TestContext.Current.CancellationToken);
        using var doc = JsonDocument.Parse(schemaJson);

        var props = doc
            .RootElement.GetProperty("properties")
            .GetProperty("Headless")
            .GetProperty("properties")
            .GetProperty("Cluster")
            .GetProperty("properties")
            .GetProperty("Dashboard")
            .GetProperty("properties");

        props.GetProperty("ChangePageSize").GetProperty("default").GetInt32().Should().Be(200);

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
                    "Cluster": {
                      "Dashboard": {
                        "ViewPolicy": "OpsView",
                        "OperatePolicy": "OpsOperate",
                        "ChangePageSize": 100
                      }
                    }
                  }
                }
                """
            )
            .Should()
            .BeEmpty();

        schema
            .Validate("""{ "Headless": { "Cluster": { "Dashboard": { "ChangePageSizee": 100 } } } }""")
            .Should()
            .NotBeEmpty();
    }

    [Fact]
    public void should_bind_cluster_dashboard_from_canonical_section_and_work_on_bare_di()
    {
        var bareServices = new ServiceCollection();
        bareServices.AddHeadlessDashboard(d => d.WithNoAuth().AddCluster());

        using (var bareProvider = bareServices.BuildServiceProvider())
        {
            bareProvider.GetRequiredService<IOptions<ClusterDashboardOptions>>().Value.ChangePageSize.Should().Be(200);
        }

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Cluster:Dashboard:ViewPolicy"] = "OpsView",
                    ["Headless:Cluster:Dashboard:ChangePageSize"] = "50",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(config);
        services.AddHeadlessDashboard(d => d.WithNoAuth().AddCluster());

        using (var provider = services.BuildServiceProvider())
        {
            var options = provider.GetRequiredService<IOptions<ClusterDashboardOptions>>().Value;
            options.ViewPolicy.Should().Be("OpsView");
            options.ChangePageSize.Should().Be(50);
        }

        var invalidConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Cluster:Dashboard:ChangePageSize"] = "0",
                }
            )
            .Build();

        var invalidServices = new ServiceCollection();
        invalidServices.AddSingleton<IConfiguration>(invalidConfig);
        invalidServices.AddHeadlessDashboard(d => d.WithNoAuth().AddCluster());

        using var invalidProvider = invalidServices.BuildServiceProvider();
        var act = () => invalidProvider.GetRequiredService<IOptions<ClusterDashboardOptions>>().Value;
        act.Should().Throw<OptionsValidationException>().WithMessage("*Headless:Cluster:Dashboard:ChangePageSize*");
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
