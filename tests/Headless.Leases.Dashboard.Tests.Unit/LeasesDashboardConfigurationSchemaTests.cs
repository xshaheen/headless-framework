// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using Headless.Dashboard;
using Headless.Leases;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NJsonSchema;

namespace Tests;

public sealed class LeasesDashboardConfigurationSchemaTests
{
    private static readonly string _RepoRoot = _FindRepoRoot();

    [Fact]
    public async Task should_validate_leases_dashboard_schema_contents_and_payloads()
    {
        LeasesDashboardOptions.SectionPath.Should().Be("Headless:Leases:Dashboard");

        var schemaPath = Path.Combine(_RepoRoot, "src", "Headless.Leases.Dashboard", "ConfigurationSchema.json");
        File.Exists(schemaPath).Should().BeTrue();

        var schemaJson = await File.ReadAllTextAsync(schemaPath, TestContext.Current.CancellationToken);
        using var doc = JsonDocument.Parse(schemaJson);

        var props = doc
            .RootElement.GetProperty("properties")
            .GetProperty("Headless")
            .GetProperty("properties")
            .GetProperty("Leases")
            .GetProperty("properties")
            .GetProperty("Dashboard")
            .GetProperty("properties");

        foreach (var property in props.EnumerateObject())
        {
            property.Value.GetProperty("description").GetString().Should().NotBeNullOrWhiteSpace();
        }

        var schema = await JsonSchema.FromJsonAsync(schemaJson, TestContext.Current.CancellationToken);

        schema
            .Validate(
                """{ "Headless": { "Leases": { "Dashboard": { "ViewPolicy": "LeasesView", "OperatePolicy": "LeasesOp" } } } }"""
            )
            .Should()
            .BeEmpty();

        schema
            .Validate("""{ "Headless": { "Leases": { "Dashboard": { "ViewPolicyy": "LeasesView" } } } }""")
            .Should()
            .NotBeEmpty();
    }

    [Fact]
    public void should_bind_leases_dashboard_from_canonical_section_and_work_on_bare_di()
    {
        var bareServices = new ServiceCollection();
        bareServices.AddHeadlessDashboard(d => d.WithNoAuth().AddLeases());

        using (var bareProvider = bareServices.BuildServiceProvider())
        {
            bareProvider.GetRequiredService<IOptions<LeasesDashboardOptions>>().Value.ViewPolicy.Should().BeNull();
        }

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Leases:Dashboard:ViewPolicy"] = "LeasesView",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(config);
        services.AddHeadlessDashboard(d => d.WithNoAuth().AddLeases());

        using (var provider = services.BuildServiceProvider())
        {
            provider.GetRequiredService<IOptions<LeasesDashboardOptions>>().Value.ViewPolicy.Should().Be("LeasesView");
        }

        var invalidConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Leases:Dashboard:ViewPolicy"] = "   ",
                }
            )
            .Build();

        var invalidServices = new ServiceCollection();
        invalidServices.AddSingleton<IConfiguration>(invalidConfig);
        invalidServices.AddHeadlessDashboard(d => d.WithNoAuth().AddLeases());

        using var invalidProvider = invalidServices.BuildServiceProvider();
        var act = () => invalidProvider.GetRequiredService<IOptions<LeasesDashboardOptions>>().Value;
        act.Should().Throw<OptionsValidationException>().WithMessage("*Headless:Leases:Dashboard:ViewPolicy*");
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
