// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using Headless.Dashboard;
using Headless.Idempotency;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NJsonSchema;

namespace Tests;

public sealed class IdempotencyDashboardConfigurationSchemaTests
{
    private readonly string _repoRoot = _FindRepoRoot();

    [Fact]
    public async Task should_validate_idempotency_dashboard_schema_and_payloads()
    {
        IdempotencyDashboardOptions.SectionPath.Should().Be("Headless:Idempotency:Dashboard");

        var schemaPath = Path.Combine(_repoRoot, "src", "Headless.Idempotency.Dashboard", "ConfigurationSchema.json");
        File.Exists(schemaPath).Should().BeTrue();

        var schemaJson = await File.ReadAllTextAsync(schemaPath, TestContext.Current.CancellationToken);
        using var doc = JsonDocument.Parse(schemaJson);

        var props = doc
            .RootElement.GetProperty("properties")
            .GetProperty("Headless")
            .GetProperty("properties")
            .GetProperty("Idempotency")
            .GetProperty("properties")
            .GetProperty("Dashboard")
            .GetProperty("properties");

        props.TryGetProperty("ViewPolicy", out _).Should().BeTrue();
        props.TryGetProperty("OperatePolicy", out _).Should().BeTrue();

        foreach (var property in props.EnumerateObject())
        {
            property.Value.GetProperty("description").GetString().Should().NotBeNullOrWhiteSpace(property.Name);
        }

        var schema = await JsonSchema.FromJsonAsync(schemaJson, TestContext.Current.CancellationToken);

        schema
            .Validate(
                """
                {
                  "Headless": {
                    "Idempotency": {
                      "Dashboard": {
                        "ViewPolicy": "Operators",
                        "OperatePolicy": "Admins"
                      }
                    }
                  }
                }
                """
            )
            .Should()
            .BeEmpty();

        schema
            .Validate("""{ "Headless": { "Idempotency": { "Dashboard": { "UnknownPolicy": "x" } } } }""")
            .Should()
            .NotBeEmpty();
    }

    [Fact]
    public void should_bind_idempotency_dashboard_options_via_parameterless_add_idempotency()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Idempotency:Dashboard:ViewPolicy"] = "IdempotencyReaders",
                    ["Headless:Idempotency:Dashboard:OperatePolicy"] = "IdempotencyAdmins",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddHeadlessIdempotency(static setup => setup.UseInMemory());
        services.AddHeadlessDashboard(static dashboard =>
        {
            dashboard.WithNoAuth();
            dashboard.AddIdempotency();
        });

        using var provider = services.BuildServiceProvider();

        var options = provider.GetRequiredService<IOptions<IdempotencyDashboardOptions>>().Value;
        options.ViewPolicy.Should().Be("IdempotencyReaders");
        options.OperatePolicy.Should().Be("IdempotencyAdmins");
    }

    [Fact]
    public void should_report_configuration_key_when_parameterless_dashboard_options_are_invalid()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Idempotency:Dashboard:ViewPolicy"] = "   ",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddHeadlessIdempotency(static setup => setup.UseInMemory());
        services.AddHeadlessDashboard(static dashboard =>
        {
            dashboard.WithNoAuth();
            dashboard.AddIdempotency();
        });

        using var provider = services.BuildServiceProvider();

        var act = () => provider.GetRequiredService<IOptions<IdempotencyDashboardOptions>>().Value;
        act.Should()
            .Throw<OptionsValidationException>()
            .Which.Failures.Should()
            .Contain(static f => f.Contains("Headless:Idempotency:Dashboard:ViewPolicy", StringComparison.Ordinal));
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
