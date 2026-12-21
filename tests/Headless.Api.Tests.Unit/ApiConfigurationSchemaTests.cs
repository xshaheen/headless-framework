// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using Headless.Api;
using Headless.MultiTenancy;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using NJsonSchema;

namespace Tests;

public sealed class ApiConfigurationSchemaTests
{
    private static readonly string _RepoRoot = _FindRepoRoot();

    [Fact]
    public async Task should_validate_api_schema_contents_defaults_and_payloads()
    {
        HeadlessCorsOptions.SectionPath.Should().Be("Headless:Api:Cors");
        HostTenantIdentifierSourceOptions.SectionPath.Should().Be("Headless:Api:MultiTenancy:Host");
        RouteTenantIdentifierSourceOptions.SectionPath.Should().Be("Headless:Api:MultiTenancy:Route");
        HeaderTenantIdentifierSourceOptions.SectionPath.Should().Be("Headless:Api:MultiTenancy:Header");

        var schemaPath = Path.Combine(_RepoRoot, "src", "Headless.Api", "ConfigurationSchema.json");
        File.Exists(schemaPath).Should().BeTrue();

        var schemaJson = await File.ReadAllTextAsync(schemaPath, TestContext.Current.CancellationToken);
        using var doc = JsonDocument.Parse(schemaJson);

        var apiProps = doc
            .RootElement.GetProperty("properties")
            .GetProperty("Headless")
            .GetProperty("properties")
            .GetProperty("Api")
            .GetProperty("properties");

        var corsProps = apiProps.GetProperty("Cors").GetProperty("properties");
        corsProps.GetProperty("ExposeFrameworkHeaders").GetProperty("default").GetBoolean().Should().BeTrue();
        corsProps.GetProperty("MaxAge").GetProperty("default").GetString().Should().Be("00:10:00");

        var routeProps = apiProps
            .GetProperty("MultiTenancy")
            .GetProperty("properties")
            .GetProperty("Route")
            .GetProperty("properties");
        routeProps.GetProperty("RouteValueName").GetProperty("default").GetString().Should().Be("tenant");
        routeProps.GetProperty("PromoteAmbientRouteValue").GetProperty("default").GetBoolean().Should().BeTrue();

        foreach (var property in corsProps.EnumerateObject())
        {
            property.Value.GetProperty("description").GetString().Should().NotBeNullOrWhiteSpace();
        }

        var schema = await JsonSchema.FromJsonAsync(schemaJson, TestContext.Current.CancellationToken);

        schema
            .Validate(
                """
                {
                  "Headless": {
                    "Api": {
                      "Cors": {
                        "AllowedOrigins": [ "https://app.example.com" ],
                        "AllowCredentials": true,
                        "admin": {
                          "AllowedOrigins": [ "https://admin.example.com" ]
                        }
                      },
                      "MultiTenancy": {
                        "Host": { "Templates": [ "{tenant}.example.com" ] },
                        "Route": { "RouteValueName": "org", "PromoteAmbientRouteValue": false },
                        "Header": { "HeaderNames": [ "X-Org" ] }
                      }
                    }
                  }
                }
                """
            )
            .Should()
            .BeEmpty();

        // Unknown scalar typo directly under Cors fails
        schema.Validate("""{ "Headless": { "Api": { "Cors": { "MaxAgee": "00:05:00" } } } }""").Should().NotBeEmpty();

        // Unknown typo inside named Cors policy fails
        schema
            .Validate("""{ "Headless": { "Api": { "Cors": { "admin": { "MaxAgee": "00:05:00" } } } } }""")
            .Should()
            .NotBeEmpty();

        // Unknown typos under MultiTenancy sections fail
        schema
            .Validate("""{ "Headless": { "Api": { "MultiTenancy": { "Host": { "Templatess": [] } } } } }""")
            .Should()
            .NotBeEmpty();
        schema
            .Validate("""{ "Headless": { "Api": { "MultiTenancy": { "Route": { "RouteValueNamee": "org" } } } } }""")
            .Should()
            .NotBeEmpty();
        schema
            .Validate("""{ "Headless": { "Api": { "MultiTenancy": { "Header": { "HeaderNamess": [] } } } } }""")
            .Should()
            .NotBeEmpty();
    }

    [Fact]
    public void should_bind_default_and_named_cors_from_canonical_sections_in_isolation()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Api:Cors:AllowedOrigins:0"] = "https://app.example.com",
                    ["Headless:Api:Cors:AllowCredentials"] = "true",
                    ["Headless:Api:Cors:admin:AllowedOrigins:0"] = "https://admin.example.com",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(config);
        services.AddHeadlessCors();
        services.AddHeadlessCors("admin");

        using var provider = services.BuildServiceProvider();
        var monitor = provider.GetRequiredService<IOptionsMonitor<HeadlessCorsOptions>>();

        var restricted = monitor.Get(HeadlessCorsConstants.RestrictedCors);
        restricted.AllowedOrigins.Should().ContainSingle().Which.Should().Be("https://app.example.com");
        restricted.AllowCredentials.Should().BeTrue();

        var admin = monitor.Get("admin");
        admin.AllowedOrigins.Should().ContainSingle().Which.Should().Be("https://admin.example.com");
        admin.AllowCredentials.Should().BeFalse();

        // Invalid default section reports canonical key
        var invalidServices = new ServiceCollection();
        invalidServices.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        invalidServices.AddHeadlessCors();

        using var invalidProvider = invalidServices.BuildServiceProvider();
        var act = () =>
            invalidProvider
                .GetRequiredService<IOptionsMonitor<HeadlessCorsOptions>>()
                .Get(HeadlessCorsConstants.RestrictedCors);
        act.Should().Throw<OptionsValidationException>().WithMessage("*Headless:Api:Cors:AllowedOrigins*");
    }

    [Fact]
    public void should_bind_tenant_identifier_sources_from_canonical_sections_and_stay_bare_di_safe()
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.Configuration.AddInMemoryCollection(
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["Headless:Api:MultiTenancy:Host:Templates:0"] = "{tenant}.example.com",
                ["Headless:Api:MultiTenancy:Route:RouteValueName"] = "org",
                ["Headless:Api:MultiTenancy:Route:PromoteAmbientRouteValue"] = "false",
                ["Headless:Api:MultiTenancy:Header:HeaderNames:0"] = "X-Org",
            }
        );

        builder.AddHeadlessTenancy(tenancy =>
            tenancy
                .Catalog(catalog => catalog.UseInMemory(static _ => { }))
                .Http(http =>
                    http.ResolveFromCatalog(sources => sources.AddHostSource().AddRouteSource().AddHeaderSource())
                )
        );

        using var host = builder.Build();
        host.Services.GetRequiredService<IOptions<HostTenantIdentifierSourceOptions>>()
            .Value.Templates.Should()
            .ContainSingle()
            .Which.Should()
            .Be("{tenant}.example.com");

        var routeOptions = host.Services.GetRequiredService<IOptions<RouteTenantIdentifierSourceOptions>>().Value;
        routeOptions.RouteValueName.Should().Be("org");
        routeOptions.PromoteAmbientRouteValue.Should().BeFalse();

        // HeaderNames replaces untouched default X-Tenant rather than appending.
        host.Services.GetRequiredService<IOptions<HeaderTenantIdentifierSourceOptions>>()
            .Value.HeaderNames.Should()
            .ContainSingle()
            .Which.Should()
            .Be("X-Org");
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
