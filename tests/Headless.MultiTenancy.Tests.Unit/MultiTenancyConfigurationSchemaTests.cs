// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using Headless.Caching;
using Headless.MultiTenancy;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using NJsonSchema;

namespace Tests;

public sealed class MultiTenancyConfigurationSchemaTests
{
    private readonly string _repoRoot = _FindRepoRoot();

    [Fact]
    public async Task should_validate_multi_tenancy_schema_sections_defaults_exclusions_and_payloads()
    {
        ConfigurationTenantStoreOptions.SectionPath.Should().Be("Headless:MultiTenancy");
        TenantCatalogOptions.SectionPath.Should().Be("Headless:MultiTenancy:Catalog");
        SetupHeadlessTenancyTelemetry.SectionPath.Should().Be("Headless:MultiTenancy:Telemetry");

        var schemaPath = Path.Combine(_repoRoot, "src", "Headless.MultiTenancy", "ConfigurationSchema.json");
        File.Exists(schemaPath).Should().BeTrue();

        var schemaJson = await File.ReadAllTextAsync(schemaPath, TestContext.Current.CancellationToken);
        using var doc = JsonDocument.Parse(schemaJson);

        var multiTenancyProps = doc
            .RootElement.GetProperty("properties")
            .GetProperty("Headless")
            .GetProperty("properties")
            .GetProperty("MultiTenancy")
            .GetProperty("properties");

        var catalogProps = multiTenancyProps.GetProperty("Catalog").GetProperty("properties");
        // Regex IdentifierPattern must be omitted.
        catalogProps.TryGetProperty(nameof(TenantCatalogOptions.IdentifierPattern), out _).Should().BeFalse();
        catalogProps.GetProperty("CacheExpiration").GetProperty("default").GetString().Should().Be("00:05:00");
        catalogProps
            .GetProperty("UnknownIdentifierCacheExpiration")
            .GetProperty("default")
            .GetString()
            .Should()
            .Be("00:00:30");
        catalogProps.GetProperty("MaxIdentifierLength").GetProperty("default").GetInt32().Should().Be(63);
        catalogProps.GetProperty("DetailedResolutionErrors").GetProperty("default").GetBoolean().Should().BeFalse();

        var telemetryProps = multiTenancyProps.GetProperty("Telemetry").GetProperty("properties");
        telemetryProps.GetProperty("EnrichLogs").GetProperty("default").GetBoolean().Should().BeTrue();
        telemetryProps.GetProperty("LogAttributeName").GetProperty("default").GetString().Should().Be("TenantId");
        telemetryProps.GetProperty("EnrichTraces").GetProperty("default").GetBoolean().Should().BeTrue();
        telemetryProps.GetProperty("AttributeName").GetProperty("default").GetString().Should().Be("tenant.id");

        foreach (var property in catalogProps.EnumerateObject())
        {
            property.Value.GetProperty("description").GetString().Should().NotBeNullOrWhiteSpace();
        }

        foreach (var property in telemetryProps.EnumerateObject())
        {
            property.Value.GetProperty("description").GetString().Should().NotBeNullOrWhiteSpace();
        }

        var schema = await JsonSchema.FromJsonAsync(schemaJson, TestContext.Current.CancellationToken);

        schema
            .Validate(
                """
                {
                  "Headless": {
                    "MultiTenancy": {
                      "Tenants": [
                        {
                          "Id": "ten_1",
                          "Identifier": "acme",
                          "Name": "Acme Inc",
                          "IsEnabled": true,
                          "ExtraProperties": {
                            "Region": "eu-west-1"
                          }
                        }
                      ],
                      "Catalog": {
                        "CacheExpiration": "00:10:00",
                        "UnknownIdentifierCacheExpiration": "00:00:15",
                        "IgnoredIdentifiers": ["www", "api"],
                        "MaxIdentifierLength": 63,
                        "DetailedResolutionErrors": false
                      },
                      "Telemetry": {
                        "EnrichLogs": true,
                        "LogAttributeName": "Tenant",
                        "EnrichTraces": true,
                        "AttributeName": "app.tenant.id"
                      }
                    }
                  }
                }
                """
            )
            .Should()
            .BeEmpty();

        schema.Validate("""{ "Headless": { "MultiTenancy": { "Tenantss": [] } } }""").Should().NotBeEmpty();
        schema
            .Validate("""{ "Headless": { "MultiTenancy": { "Catalog": { "MaxIdentifierLengthh": 63 } } } }""")
            .Should()
            .NotBeEmpty();
        schema
            .Validate("""{ "Headless": { "MultiTenancy": { "Telemetry": { "AttributeNamee": "x" } } } }""")
            .Should()
            .NotBeEmpty();
    }

    [Fact]
    public async Task should_bind_tenants_catalog_and_telemetry_from_canonical_sections()
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Configuration.AddInMemoryCollection(
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["Headless:MultiTenancy:Tenants:0:Id"] = "ten_1",
                ["Headless:MultiTenancy:Tenants:0:Identifier"] = "acme",
                ["Headless:MultiTenancy:Tenants:0:Name"] = "Acme",
                ["Headless:MultiTenancy:Catalog:CacheExpiration"] = "00:08:00",
                ["Headless:MultiTenancy:Catalog:MaxIdentifierLength"] = "128",
                ["Headless:MultiTenancy:Telemetry:LogAttributeName"] = "Tenant",
                ["Headless:MultiTenancy:Telemetry:AttributeName"] = "app.tenant.id",
            }
        );

        builder.Services.AddHeadlessCaching(caching => caching.UseInMemory());
        builder.AddHeadlessTenancy(tenancy =>
        {
            tenancy.Catalog(catalog =>
            {
                catalog.Configure();
                catalog.UseConfiguration();
            });
            tenancy.Telemetry();
        });

        await using var provider = builder.Services.BuildServiceProvider();

        var catalogOptions = provider.GetRequiredService<IOptions<TenantCatalogOptions>>().Value;
        catalogOptions.CacheExpiration.Should().Be(TimeSpan.FromMinutes(8));
        catalogOptions.MaxIdentifierLength.Should().Be(128);

        var telemetryOptions = provider.GetRequiredService<IOptions<TenantTelemetryOptions>>().Value;
        telemetryOptions.LogAttributeName.Should().Be("Tenant");
        telemetryOptions.AttributeName.Should().Be("app.tenant.id");

        using var scope = provider.CreateScope();
        var catalogService = scope.ServiceProvider.GetRequiredService<ITenantCatalogService>();
        var outcome = await catalogService.ResolveAsync("acme", TestContext.Current.CancellationToken);
        outcome.Kind.Should().Be(TenantResolutionKind.Resolved);
        outcome.Tenant!.Id.Should().Be("ten_1");
    }

    [Fact]
    public void should_bind_catalog_and_telemetry_via_iconfiguration_and_service_provider_overloads()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Custom:Catalog:MaxIdentifierLength"] = "100",
                    ["Custom:Telemetry:LogAttributeName"] = "CustomTenant",
                }
            )
            .Build();

        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddSingleton(new AttributeNameHolder("custom.tenant.id"));
        builder.Services.AddHeadlessCaching(caching => caching.UseInMemory());
        builder.AddHeadlessTenancy(tenancy =>
        {
            tenancy.Catalog(catalog =>
            {
                catalog.Configure(configuration.GetSection("Custom:Catalog"));
                catalog.Configure((options, _) => options.DetailedResolutionErrors = true);
                catalog.UseInMemory(_ => { });
            });
            tenancy.Telemetry(configuration.GetSection("Custom:Telemetry"));
            tenancy.Telemetry(
                (options, sp) => options.AttributeName = sp.GetRequiredService<AttributeNameHolder>().Name
            );
        });

        using var provider = builder.Services.BuildServiceProvider();

        var catalogOptions = provider.GetRequiredService<IOptions<TenantCatalogOptions>>().Value;
        catalogOptions.MaxIdentifierLength.Should().Be(100);
        catalogOptions.DetailedResolutionErrors.Should().BeTrue();

        var telemetryOptions = provider.GetRequiredService<IOptions<TenantTelemetryOptions>>().Value;
        telemetryOptions.LogAttributeName.Should().Be("CustomTenant");
        telemetryOptions.AttributeName.Should().Be("custom.tenant.id");
    }

    [Fact]
    public void should_report_key_aware_validation_errors_for_invalid_multi_tenancy_sections()
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Configuration.AddInMemoryCollection(
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["Headless:MultiTenancy:Tenants:0:Id"] = "",
                ["Headless:MultiTenancy:Tenants:0:Identifier"] = "acme",
                ["Headless:MultiTenancy:Catalog:MaxIdentifierLength"] = "0",
                ["Headless:MultiTenancy:Telemetry:AttributeName"] = "",
            }
        );

        builder.Services.AddHeadlessCaching(caching => caching.UseInMemory());
        builder.AddHeadlessTenancy(tenancy =>
        {
            tenancy.Catalog(catalog =>
            {
                catalog.Configure();
                catalog.UseConfiguration();
            });
            tenancy.Telemetry();
            tenancy.Telemetry(options => options.EnrichTraces = false);
        });

        using var provider = builder.Services.BuildServiceProvider();

        var storeAct = () => provider.GetRequiredService<IOptions<ConfigurationTenantStoreOptions>>().Value;
        var storeEx = storeAct
            .Should()
            .Throw<OptionsValidationException>()
            .WithMessage("*Headless:MultiTenancy:Tenants*")
            .Which;
        storeEx.Failures.Should().ContainSingle();

        var catalogAct = () => provider.GetRequiredService<IOptions<TenantCatalogOptions>>().Value;
        var catalogEx = catalogAct
            .Should()
            .Throw<OptionsValidationException>()
            .WithMessage("*Headless:MultiTenancy:Catalog:MaxIdentifierLength*")
            .Which;
        catalogEx.Failures.Should().ContainSingle();

        var telemetryAct = () => provider.GetRequiredService<IOptions<TenantTelemetryOptions>>().Value;
        var telemetryEx = telemetryAct
            .Should()
            .Throw<OptionsValidationException>()
            .WithMessage("*Headless:MultiTenancy:Telemetry:AttributeName*")
            .Which;
        telemetryEx.Failures.Should().ContainSingle();
    }

    private sealed record AttributeNameHolder(string Name);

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
