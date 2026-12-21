// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using Headless.Cloudflare;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NJsonSchema;

namespace Tests;

public sealed class CloudflareAspNetCoreConfigurationSchemaTests
{
    private static readonly string _RepoRoot = _FindRepoRoot();

    [Fact]
    public async Task should_validate_cloudflare_aspnetcore_schema_contents_defaults_and_payloads()
    {
        CloudflareProxyOptions.SectionPath.Should().Be("Headless:Cloudflare:Proxy");
        CloudflareGeolocationOptions.SectionPath.Should().Be("Headless:Cloudflare:Geolocation");
        CloudflareAccessOptions.SectionPath.Should().Be("Headless:Cloudflare:Access");

        var schemaPath = Path.Combine(_RepoRoot, "src", "Headless.Cloudflare.AspNetCore", "ConfigurationSchema.json");
        File.Exists(schemaPath).Should().BeTrue();

        var schemaJson = await File.ReadAllTextAsync(schemaPath, TestContext.Current.CancellationToken);
        using var doc = JsonDocument.Parse(schemaJson);

        var cfProps = doc
            .RootElement.GetProperty("properties")
            .GetProperty("Headless")
            .GetProperty("properties")
            .GetProperty("Cloudflare")
            .GetProperty("properties");

        var proxyProps = cfProps.GetProperty("Proxy").GetProperty("properties");
        proxyProps.GetProperty("EnableLogEnrichment").GetProperty("default").GetBoolean().Should().BeTrue();
        proxyProps.GetProperty("RejectUnverifiedRequests").GetProperty("default").GetBoolean().Should().BeFalse();

        var geoProps = cfProps.GetProperty("Geolocation").GetProperty("properties");
        geoProps.GetProperty("FallbackMode").GetProperty("default").GetString().Should().Be("EnrichWithGeolocator");

        var accessProps = cfProps.GetProperty("Access").GetProperty("properties");
        foreach (
            var property in proxyProps
                .EnumerateObject()
                .Concat(geoProps.EnumerateObject())
                .Concat(accessProps.EnumerateObject())
        )
        {
            property.Value.GetProperty("description").GetString().Should().NotBeNullOrWhiteSpace();
        }

        var schema = await JsonSchema.FromJsonAsync(schemaJson, TestContext.Current.CancellationToken);

        schema
            .Validate(
                """
                {
                  "Headless": {
                    "Cloudflare": {
                      "Proxy": {
                        "RejectUnverifiedRequests": true,
                        "TrustLoopbackProxy": true,
                        "ExcludedPaths": [ "/health" ]
                      },
                      "Geolocation": {
                        "FallbackMode": "CloudflareOnly"
                      },
                      "Access": {
                        "TeamDomain": "myteam.cloudflareaccess.com",
                        "AllowedAudiences": [ "aud-1" ],
                        "AdminTeam": {
                          "TeamDomain": "admin.cloudflareaccess.com",
                          "AllowedAudiences": [ "aud-admin" ]
                        }
                      }
                    }
                  }
                }
                """
            )
            .Should()
            .BeEmpty();

        schema
            .Validate("""{ "Headless": { "Cloudflare": { "Geolocation": { "FallbackMode": "Invalid" } } } }""")
            .Should()
            .NotBeEmpty();

        schema
            .Validate("""{ "Headless": { "Cloudflare": { "Proxy": { "TrustLoopbackProxyy": true } } } }""")
            .Should()
            .NotBeEmpty();

        schema
            .Validate("""{ "Headless": { "Cloudflare": { "Access": { "AdminTeam": { "TeamDomainn": "a.com" } } } } }""")
            .Should()
            .NotBeEmpty();
    }

    [Fact]
    public void should_bind_proxy_geolocation_and_access_from_canonical_sections()
    {
        // Bare DI for Proxy + Geolocation succeeds with defaults.
        var bareServices = new ServiceCollection();
        bareServices.AddHeadlessCloudflare(cf => cf.UseCloudflareProxy().UseCloudflareGeolocation());

        using (var bareProvider = bareServices.BuildServiceProvider())
        {
            bareProvider
                .GetRequiredService<IOptions<CloudflareProxyOptions>>()
                .Value.RejectUnverifiedRequests.Should()
                .BeFalse();
            bareProvider
                .GetRequiredService<IOptions<CloudflareGeolocationOptions>>()
                .Value.FallbackMode.Should()
                .Be(CloudflareGeolocationFallbackMode.EnrichWithGeolocator);
        }

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Cloudflare:Proxy:TrustLoopbackProxy"] = "true",
                    ["Headless:Cloudflare:Geolocation:FallbackMode"] = "CloudflareOnly",
                    ["Headless:Cloudflare:Access:TeamDomain"] = "myteam.cloudflareaccess.com",
                    ["Headless:Cloudflare:Access:AllowedAudiences:0"] = "aud-default",
                    ["Headless:Cloudflare:Access:AllowServiceTokens"] = "true",
                    ["Headless:Cloudflare:Access:AdminTeam:TeamDomain"] = "admin.cloudflareaccess.com",
                    ["Headless:Cloudflare:Access:AdminTeam:AllowedAudiences:0"] = "aud-admin",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(config);
        services.AddHeadlessCloudflare(cf => cf.UseCloudflareProxy().UseCloudflareGeolocation());
        services.AddAuthentication().AddCloudflareAccess().AddCloudflareAccess("AdminTeam");

        using var provider = services.BuildServiceProvider();
        provider.GetRequiredService<IOptions<CloudflareProxyOptions>>().Value.TrustLoopbackProxy.Should().BeTrue();
        provider
            .GetRequiredService<IOptions<CloudflareGeolocationOptions>>()
            .Value.FallbackMode.Should()
            .Be(CloudflareGeolocationFallbackMode.CloudflareOnly);

        var monitor = provider.GetRequiredService<IOptionsMonitor<CloudflareAccessOptions>>();
        var defaultAccess = monitor.Get(CloudflareAccessDefaults.AuthenticationScheme);
        defaultAccess.TeamDomain.Should().Be("myteam.cloudflareaccess.com");
        defaultAccess.AllowServiceTokens.Should().BeTrue();

        var namedAccess = monitor.Get("AdminTeam");
        namedAccess.TeamDomain.Should().Be("admin.cloudflareaccess.com");
        namedAccess.AllowServiceTokens.Should().BeFalse();

        // Missing TeamDomain reports canonical key.
        var invalidServices = new ServiceCollection();
        invalidServices.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        invalidServices.AddAuthentication().AddCloudflareAccess();

        using var invalidProvider = invalidServices.BuildServiceProvider();
        var act = () =>
            invalidProvider
                .GetRequiredService<IOptionsMonitor<CloudflareAccessOptions>>()
                .Get(CloudflareAccessDefaults.AuthenticationScheme);
        act.Should().Throw<OptionsValidationException>().WithMessage("*Headless:Cloudflare:Access:TeamDomain*");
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
