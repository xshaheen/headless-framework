// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using FluentValidation;
using Headless.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NJsonSchema;

namespace Tests.Options;

public sealed class HostingConfigurationSchemaTests
{
    private static readonly string _RepoRoot = _FindRepoRoot();

    [Fact]
    public async Task should_validate_hosting_schema_contents_defaults_and_payloads()
    {
        ProductionGuardOptions.SectionPath.Should().Be("ProductionGuard");
        HeadlessHealthCheckOptions.SectionPath.Should().Be("Headless:HealthChecks");

        var schemaPath = Path.Combine(_RepoRoot, "src", "Headless.Hosting", "ConfigurationSchema.json");
        File.Exists(schemaPath).Should().BeTrue();

        var schemaJson = await File.ReadAllTextAsync(schemaPath, TestContext.Current.CancellationToken);
        using var doc = JsonDocument.Parse(schemaJson);

        var productionGuardProps = doc
            .RootElement.GetProperty("properties")
            .GetProperty("ProductionGuard")
            .GetProperty("properties");
        productionGuardProps
            .GetProperty("AllowedRules")
            .GetProperty("description")
            .GetString()
            .Should()
            .NotBeNullOrWhiteSpace();

        var healthCheckProps = doc
            .RootElement.GetProperty("properties")
            .GetProperty("Headless")
            .GetProperty("properties")
            .GetProperty("HealthChecks")
            .GetProperty("properties");

        healthCheckProps.GetProperty("Enabled").GetProperty("default").GetBoolean().Should().BeTrue();
        healthCheckProps.GetProperty("FailureStatus").GetProperty("default").GetString().Should().Be("Unhealthy");

        foreach (var property in healthCheckProps.EnumerateObject())
        {
            property.Value.GetProperty("description").GetString().Should().NotBeNullOrWhiteSpace();
        }

        var schema = await JsonSchema.FromJsonAsync(schemaJson, TestContext.Current.CancellationToken);

        // Valid ProductionGuard and named Headless:HealthChecks payloads
        schema
            .Validate(
                """
                {
                  "ProductionGuard": {
                    "AllowedRules": [ "Fencing.InMemory" ]
                  },
                  "Headless": {
                    "HealthChecks": {
                      "cache-redis": {
                        "Enabled": false,
                        "FailureStatus": "Degraded",
                        "Timeout": "00:00:05",
                        "Tags": [ "cache" ],
                        "TestCommand": "PING"
                      }
                    }
                  }
                }
                """
            )
            .Should()
            .BeEmpty();

        // Unknown typo under ProductionGuard fails
        schema.Validate("""{ "ProductionGuard": { "AllowedRuless": [] } }""").Should().NotBeEmpty();

        // Unknown scalar key directly under Headless:HealthChecks fails
        schema.Validate("""{ "Headless": { "HealthChecks": { "Enabledd": false } } }""").Should().NotBeEmpty();

        // Unknown key inside named health check section fails
        schema
            .Validate("""{ "Headless": { "HealthChecks": { "cache-redis": { "Enabledd": false } } } }""")
            .Should()
            .NotBeEmpty();

        // Invalid enum value fails
        schema
            .Validate("""{ "Headless": { "HealthChecks": { "cache-redis": { "FailureStatus": "NotAStatus" } } } }""")
            .Should()
            .NotBeEmpty();
    }

    [Fact]
    public void should_bind_production_guard_from_canonical_section_and_report_key_on_validation_error()
    {
        var validConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["ProductionGuard:AllowedRules:0"] = ProductionGuardRules.FencingInMemory,
                }
            )
            .Build();

        var validServices = new ServiceCollection();
        validServices.AddSingleton<IConfiguration>(validConfig);
        validServices.ConfigureProductionGuard();

        using var validProvider = validServices.BuildServiceProvider();
        var options = validProvider.GetRequiredService<IOptions<ProductionGuardOptions>>().Value;
        options.AllowedRules.Should().ContainSingle().Which.Should().Be(ProductionGuardRules.FencingInMemory);

        var invalidConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal) { ["ProductionGuard:AllowedRules:0"] = "" }
            )
            .Build();

        var invalidServices = new ServiceCollection();
        invalidServices.AddSingleton<IConfiguration>(invalidConfig);
        invalidServices.ConfigureProductionGuard();

        using var invalidProvider = invalidServices.BuildServiceProvider();
        var act = () => invalidProvider.GetRequiredService<IOptions<ProductionGuardOptions>>().Value;
        act.Should().Throw<OptionsValidationException>().WithMessage("*ProductionGuard:AllowedRules:0*");
    }

    [Fact]
    public void should_bind_optional_section_safely_with_and_without_configuration_and_support_reload()
    {
        // Bare ServiceCollection without IConfiguration succeeds with defaults.
        var bareServices = new ServiceCollection();
        bareServices.ConfigureOptionalSection<SampleOptionalOptions, SampleOptionalOptionsValidator>("Headless:Sample");

        using var bareProvider = bareServices.BuildServiceProvider();
        var bareMonitor = bareProvider.GetRequiredService<IOptionsMonitor<SampleOptionalOptions>>();
        bareMonitor.CurrentValue.MaxItems.Should().Be(10);

        // With reloadable IConfiguration, binds section, reloads on change, and reports key on failure.
        var source = new ReloadableMemorySource(
            new Dictionary<string, string?>(StringComparer.Ordinal) { ["Headless:Sample:MaxItems"] = "25" }
        );
        var configRoot = new ConfigurationBuilder().Add(source).Build();

        var configuredServices = new ServiceCollection();
        configuredServices.AddSingleton<IConfiguration>(configRoot);
        configuredServices.ConfigureOptionalSection<SampleOptionalOptions, SampleOptionalOptionsValidator>(
            "Headless:Sample"
        );

        using var configuredProvider = configuredServices.BuildServiceProvider();
        var monitor = configuredProvider.GetRequiredService<IOptionsMonitor<SampleOptionalOptions>>();
        monitor.CurrentValue.MaxItems.Should().Be(25);

        source.Update("Headless:Sample:MaxItems", "42");
        monitor.CurrentValue.MaxItems.Should().Be(42);

        // Invalid value in optional section reports canonical key.
        var invalidConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal) { ["Headless:Sample:MaxItems"] = "0" }
            )
            .Build();

        var invalidServices = new ServiceCollection();
        invalidServices.AddSingleton<IConfiguration>(invalidConfig);
        invalidServices.ConfigureOptionalSection<SampleOptionalOptions, SampleOptionalOptionsValidator>(
            "Headless:Sample"
        );

        using var invalidProvider = invalidServices.BuildServiceProvider();
        var act = () => invalidProvider.GetRequiredService<IOptions<SampleOptionalOptions>>().Value;
        act.Should().Throw<OptionsValidationException>().WithMessage("*Headless:Sample:MaxItems*");
    }

    private sealed class SampleOptionalOptions
    {
        public int MaxItems { get; set; } = 10;
    }

    private sealed class SampleOptionalOptionsValidator : AbstractValidator<SampleOptionalOptions>
    {
        public SampleOptionalOptionsValidator()
        {
            RuleFor(x => x.MaxItems).GreaterThan(0);
        }
    }

    private sealed class ReloadableMemorySource(IDictionary<string, string?> initialData) : IConfigurationSource
    {
        private ReloadableMemoryProvider? _provider;

        public IConfigurationProvider Build(IConfigurationBuilder builder)
        {
            _provider = new ReloadableMemoryProvider(initialData);
            return _provider;
        }

        public void Update(string key, string? value)
        {
            _provider!.Set(key, value);
            _provider.TriggerReload();
        }
    }

    private sealed class ReloadableMemoryProvider : ConfigurationProvider
    {
        public ReloadableMemoryProvider(IDictionary<string, string?> initialData)
        {
            foreach (var pair in initialData)
            {
                Data[pair.Key] = pair.Value;
            }
        }

        public void TriggerReload() => OnReload();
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
