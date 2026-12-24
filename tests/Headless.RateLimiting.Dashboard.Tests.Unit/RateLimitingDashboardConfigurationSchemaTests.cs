// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using Headless.Dashboard;
using Headless.RateLimiting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NJsonSchema;

namespace Tests;

public sealed class RateLimitingDashboardConfigurationSchemaTests
{
    private static readonly string _RepoRoot = _FindRepoRoot();

    [Fact]
    public async Task should_validate_rate_limiting_dashboard_schema_contents_and_payloads()
    {
        RateLimitingDashboardOptions.SectionPath.Should().Be("Headless:RateLimiting:Dashboard");

        var schemaPath = Path.Combine(_RepoRoot, "src", "Headless.RateLimiting.Dashboard", "ConfigurationSchema.json");
        File.Exists(schemaPath).Should().BeTrue();

        var schemaJson = await File.ReadAllTextAsync(schemaPath, TestContext.Current.CancellationToken);
        using var doc = JsonDocument.Parse(schemaJson);

        var props = doc
            .RootElement.GetProperty("properties")
            .GetProperty("Headless")
            .GetProperty("properties")
            .GetProperty("RateLimiting")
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
                """{ "Headless": { "RateLimiting": { "Dashboard": { "ViewPolicy": "RlView", "OperatePolicy": "RlOp" } } } }"""
            )
            .Should()
            .BeEmpty();

        schema
            .Validate("""{ "Headless": { "RateLimiting": { "Dashboard": { "ViewPolicyy": "RlView" } } } }""")
            .Should()
            .NotBeEmpty();
    }

    [Fact]
    public void should_bind_rate_limiting_dashboard_from_canonical_section_and_work_on_bare_di()
    {
        var bareServices = new ServiceCollection();
        bareServices.AddHeadlessDashboard(d => d.WithNoAuth().AddRateLimiting());

        using (var bareProvider = bareServices.BuildServiceProvider())
        {
            bareProvider
                .GetRequiredService<IOptions<RateLimitingDashboardOptions>>()
                .Value.ViewPolicy.Should()
                .BeNull();
        }

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:RateLimiting:Dashboard:ViewPolicy"] = "RlView",
                    ["Headless:RateLimiting:Dashboard:OperatePolicy"] = "RlOp",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(config);
        services.AddHeadlessDashboard(d => d.WithNoAuth().AddRateLimiting());

        using (var provider = services.BuildServiceProvider())
        {
            var options = provider.GetRequiredService<IOptions<RateLimitingDashboardOptions>>().Value;
            options.ViewPolicy.Should().Be("RlView");
            options.OperatePolicy.Should().Be("RlOp");
        }

        var invalidConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:RateLimiting:Dashboard:OperatePolicy"] = "   ",
                }
            )
            .Build();

        var invalidServices = new ServiceCollection();
        invalidServices.AddSingleton<IConfiguration>(invalidConfig);
        invalidServices.AddHeadlessDashboard(d => d.WithNoAuth().AddRateLimiting());

        using var invalidProvider = invalidServices.BuildServiceProvider();
        var act = () => invalidProvider.GetRequiredService<IOptions<RateLimitingDashboardOptions>>().Value;
        act.Should().Throw<OptionsValidationException>().WithMessage("*Headless:RateLimiting:Dashboard:OperatePolicy*");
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
