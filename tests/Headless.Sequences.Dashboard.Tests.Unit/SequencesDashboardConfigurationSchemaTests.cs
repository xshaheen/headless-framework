// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using Headless.Dashboard;
using Headless.Sequences;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NJsonSchema;

namespace Tests;

public sealed class SequencesDashboardConfigurationSchemaTests
{
    private static readonly string _RepoRoot = _FindRepoRoot();

    [Fact]
    public async Task should_validate_sequences_dashboard_schema_contents_and_payloads()
    {
        SequencesDashboardOptions.SectionPath.Should().Be("Headless:Sequences:Dashboard");

        var schemaPath = Path.Combine(_RepoRoot, "src", "Headless.Sequences.Dashboard", "ConfigurationSchema.json");
        File.Exists(schemaPath).Should().BeTrue();

        var schemaJson = await File.ReadAllTextAsync(schemaPath, TestContext.Current.CancellationToken);
        using var doc = JsonDocument.Parse(schemaJson);

        var props = doc
            .RootElement.GetProperty("properties")
            .GetProperty("Headless")
            .GetProperty("properties")
            .GetProperty("Sequences")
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
                """{ "Headless": { "Sequences": { "Dashboard": { "ViewPolicy": "SeqView", "OperatePolicy": "SeqOp" } } } }"""
            )
            .Should()
            .BeEmpty();

        schema
            .Validate("""{ "Headless": { "Sequences": { "Dashboard": { "ViewPolicyy": "SeqView" } } } }""")
            .Should()
            .NotBeEmpty();
    }

    [Fact]
    public void should_bind_sequences_dashboard_from_canonical_section_and_work_on_bare_di()
    {
        var bareServices = new ServiceCollection();
        bareServices.AddHeadlessDashboard(d => d.WithNoAuth().AddSequences());

        using (var bareProvider = bareServices.BuildServiceProvider())
        {
            bareProvider.GetRequiredService<IOptions<SequencesDashboardOptions>>().Value.ViewPolicy.Should().BeNull();
        }

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Sequences:Dashboard:ViewPolicy"] = "SeqView",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(config);
        services.AddHeadlessDashboard(d => d.WithNoAuth().AddSequences());

        using (var provider = services.BuildServiceProvider())
        {
            provider.GetRequiredService<IOptions<SequencesDashboardOptions>>().Value.ViewPolicy.Should().Be("SeqView");
        }

        var invalidConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Sequences:Dashboard:ViewPolicy"] = "   ",
                }
            )
            .Build();

        var invalidServices = new ServiceCollection();
        invalidServices.AddSingleton<IConfiguration>(invalidConfig);
        invalidServices.AddHeadlessDashboard(d => d.WithNoAuth().AddSequences());

        using var invalidProvider = invalidServices.BuildServiceProvider();
        var act = () => invalidProvider.GetRequiredService<IOptions<SequencesDashboardOptions>>().Value;
        act.Should().Throw<OptionsValidationException>().WithMessage("*Headless:Sequences:Dashboard:ViewPolicy*");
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
