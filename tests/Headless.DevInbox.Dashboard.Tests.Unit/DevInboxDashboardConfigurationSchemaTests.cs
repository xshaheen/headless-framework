// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using Headless.Dashboard;
using Headless.DevInbox.Dashboard;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NJsonSchema;

namespace Tests;

public sealed class DevInboxDashboardConfigurationSchemaTests
{
    private static readonly string _RepoRoot = _FindRepoRoot();

    [Fact]
    public async Task should_validate_dev_inbox_dashboard_schema_contents_and_payloads()
    {
        DevInboxDashboardOptions.SectionPath.Should().Be("Headless:DevInbox:Dashboard");

        var schemaPath = Path.Combine(_RepoRoot, "src", "Headless.DevInbox.Dashboard", "ConfigurationSchema.json");
        File.Exists(schemaPath).Should().BeTrue();

        var schemaJson = await File.ReadAllTextAsync(schemaPath, TestContext.Current.CancellationToken);
        using var doc = JsonDocument.Parse(schemaJson);

        var props = doc
            .RootElement.GetProperty("properties")
            .GetProperty("Headless")
            .GetProperty("properties")
            .GetProperty("DevInbox")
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
                """{ "Headless": { "DevInbox": { "Dashboard": { "ViewPolicy": "DevView", "OperatePolicy": "DevOperate" } } } }"""
            )
            .Should()
            .BeEmpty();

        schema
            .Validate("""{ "Headless": { "DevInbox": { "Dashboard": { "ViewPolicyy": "DevView" } } } }""")
            .Should()
            .NotBeEmpty();
    }

    [Fact]
    public void should_bind_dev_inbox_dashboard_from_canonical_section_and_work_on_bare_di()
    {
        var bareServices = new ServiceCollection();
        bareServices.AddHeadlessDashboard(d => d.WithNoAuth().AddDevInbox());

        using (var bareProvider = bareServices.BuildServiceProvider())
        {
            bareProvider.GetRequiredService<IOptions<DevInboxDashboardOptions>>().Value.ViewPolicy.Should().BeNull();
        }

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:DevInbox:Dashboard:ViewPolicy"] = "DevView",
                    ["Headless:DevInbox:Dashboard:OperatePolicy"] = "DevOperate",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(config);
        services.AddHeadlessDashboard(d => d.WithNoAuth().AddDevInbox());

        using (var provider = services.BuildServiceProvider())
        {
            var options = provider.GetRequiredService<IOptions<DevInboxDashboardOptions>>().Value;
            options.ViewPolicy.Should().Be("DevView");
            options.OperatePolicy.Should().Be("DevOperate");
        }

        var invalidConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:DevInbox:Dashboard:ViewPolicy"] = "   ",
                }
            )
            .Build();

        var invalidServices = new ServiceCollection();
        invalidServices.AddSingleton<IConfiguration>(invalidConfig);
        invalidServices.AddHeadlessDashboard(d => d.WithNoAuth().AddDevInbox());

        using var invalidProvider = invalidServices.BuildServiceProvider();
        var act = () => invalidProvider.GetRequiredService<IOptions<DevInboxDashboardOptions>>().Value;
        act.Should().Throw<OptionsValidationException>().WithMessage("*Headless:DevInbox:Dashboard:ViewPolicy*");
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
