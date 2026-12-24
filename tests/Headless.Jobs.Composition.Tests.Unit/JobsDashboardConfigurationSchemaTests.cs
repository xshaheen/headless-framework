// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using Headless.Dashboard;
using Headless.Jobs;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NJsonSchema;

namespace Tests;

public sealed class JobsDashboardConfigurationSchemaTests
{
    private static readonly string _RepoRoot = _FindRepoRoot();

    [Fact]
    public async Task should_validate_jobs_dashboard_schema_contents_defaults_and_payloads()
    {
        JobsDashboardOptions.SectionPath.Should().Be("Headless:Jobs:Dashboard");

        var schemaPath = Path.Combine(_RepoRoot, "src", "Headless.Jobs.Dashboard", "ConfigurationSchema.json");
        File.Exists(schemaPath).Should().BeTrue();

        var schemaJson = await File.ReadAllTextAsync(schemaPath, TestContext.Current.CancellationToken);
        using var doc = JsonDocument.Parse(schemaJson);

        var props = doc
            .RootElement.GetProperty("properties")
            .GetProperty("Headless")
            .GetProperty("properties")
            .GetProperty("Jobs")
            .GetProperty("properties")
            .GetProperty("Dashboard")
            .GetProperty("properties");

        props.GetProperty("ChangeOverlapWindow").GetProperty("default").GetString().Should().Be("00:00:05");
        props.GetProperty("ChangePageSize").GetProperty("default").GetInt32().Should().Be(200);
        props.GetProperty("TraceLimit").GetProperty("default").GetInt32().Should().Be(500);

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
                    "Jobs": {
                      "Dashboard": {
                        "ViewPolicy": "JobsView",
                        "OperatePolicy": "JobsOperate",
                        "PayloadPolicy": "JobsPayloadReaders",
                        "ChangeOverlapWindow": "00:00:10",
                        "ChangePageSize": 100,
                        "TraceLimit": 250
                      }
                    }
                  }
                }
                """
            )
            .Should()
            .BeEmpty();

        schema
            .Validate("""{ "Headless": { "Jobs": { "Dashboard": { "TraceLimitt": 250 } } } }""")
            .Should()
            .NotBeEmpty();
    }

    [Fact]
    public void should_bind_jobs_dashboard_from_canonical_section_and_work_on_bare_di()
    {
        var bareServices = new ServiceCollection();
        bareServices.AddHeadlessDashboard(d => d.WithNoAuth().AddJobs());

        using (var bareProvider = bareServices.BuildServiceProvider())
        {
            bareProvider.GetRequiredService<IOptions<JobsDashboardOptions>>().Value.TraceLimit.Should().Be(500);
        }

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Jobs:Dashboard:ViewPolicy"] = "JobsView",
                    ["Headless:Jobs:Dashboard:PayloadPolicy"] = "JobsPayloadReaders",
                    ["Headless:Jobs:Dashboard:TraceLimit"] = "300",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(config);
        services.AddHeadlessDashboard(d => d.WithNoAuth().AddJobs());

        using (var provider = services.BuildServiceProvider())
        {
            var options = provider.GetRequiredService<IOptions<JobsDashboardOptions>>().Value;
            options.ViewPolicy.Should().Be("JobsView");
            options.PayloadPolicy.Should().Be("JobsPayloadReaders");
            options.TraceLimit.Should().Be(300);
        }

        var invalidConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal) { ["Headless:Jobs:Dashboard:TraceLimit"] = "0" }
            )
            .Build();

        var invalidServices = new ServiceCollection();
        invalidServices.AddSingleton<IConfiguration>(invalidConfig);
        invalidServices.AddHeadlessDashboard(d => d.WithNoAuth().AddJobs());

        using var invalidProvider = invalidServices.BuildServiceProvider();
        var act = () => invalidProvider.GetRequiredService<IOptions<JobsDashboardOptions>>().Value;
        act.Should().Throw<OptionsValidationException>().WithMessage("*Headless:Jobs:Dashboard:TraceLimit*");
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
