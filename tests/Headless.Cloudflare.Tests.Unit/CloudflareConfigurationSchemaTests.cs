// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using Headless.Cloudflare;
using Headless.Testing.Tests;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NJsonSchema;

namespace Tests;

public sealed class CloudflareConfigurationSchemaTests : TestBase
{
    private static readonly string _RepoRoot = _FindRepoRoot();

    [Fact]
    public async Task should_validate_cloudflare_schema_contents_defaults_and_payloads()
    {
        CloudflareIpRangeOptions.SectionPath.Should().Be("Headless:Cloudflare:IpRanges");
        CloudflareCachePurgerOptions.SectionPath.Should().Be("Headless:Cloudflare:CachePurge");

        var schemaPath = Path.Combine(_RepoRoot, "src", "Headless.Cloudflare", "ConfigurationSchema.json");
        File.Exists(schemaPath).Should().BeTrue();

        var schemaJson = await File.ReadAllTextAsync(schemaPath, AbortToken);
        using var doc = JsonDocument.Parse(schemaJson);

        var cfProps = doc
            .RootElement.GetProperty("properties")
            .GetProperty("Headless")
            .GetProperty("properties")
            .GetProperty("Cloudflare")
            .GetProperty("properties");

        var ipProps = cfProps.GetProperty("IpRanges").GetProperty("properties");
        ipProps.GetProperty("EnableBackgroundRefresh").GetProperty("default").GetBoolean().Should().BeFalse();
        ipProps.GetProperty("RefreshInterval").GetProperty("default").GetString().Should().Be("1.00:00:00");
        ipProps.GetProperty("RetryDelay").GetProperty("default").GetString().Should().Be("00:15:00");

        var purgeProps = cfProps.GetProperty("CachePurge").GetProperty("properties");
        purgeProps
            .GetProperty("ApiBaseUrl")
            .GetProperty("default")
            .GetString()
            .Should()
            .Be("https://api.cloudflare.com/client/v4/");

        foreach (var property in ipProps.EnumerateObject().Concat(purgeProps.EnumerateObject()))
        {
            property.Value.GetProperty("description").GetString().Should().NotBeNullOrWhiteSpace();
        }

        var schema = await JsonSchema.FromJsonAsync(schemaJson, AbortToken);

        schema
            .Validate(
                """
                {
                  "Headless": {
                    "Cloudflare": {
                      "IpRanges": {
                        "EnableBackgroundRefresh": true,
                        "RefreshInterval": "12:00:00"
                      },
                      "CachePurge": {
                        "ZoneId": "0123456789abcdef0123456789abcdef",
                        "ApiToken": "token-value",
                        "assets": {
                          "ZoneId": "fedcba9876543210fedcba9876543210",
                          "ApiToken": "assets-token"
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
            .Validate("""{ "Headless": { "Cloudflare": { "IpRanges": { "RetryDelayy": "00:05:00" } } } }""")
            .Should()
            .NotBeEmpty();

        schema
            .Validate("""{ "Headless": { "Cloudflare": { "CachePurge": { "ZoneIdd": "abc" } } } }""")
            .Should()
            .NotBeEmpty();

        schema
            .Validate("""{ "Headless": { "Cloudflare": { "CachePurge": { "assets": { "ZoneIdd": "abc" } } } } }""")
            .Should()
            .NotBeEmpty();
    }

    [Fact]
    public async Task should_bind_ip_ranges_and_cache_purge_zones_from_canonical_sections()
    {
        // Bare DI for UseIpRanges() works with defaults.
        var bareServices = new ServiceCollection();
        bareServices.AddHeadlessCloudflare(cf => cf.UseIpRanges());

        using (var bareProvider = bareServices.BuildServiceProvider())
        {
            bareProvider
                .GetRequiredService<IOptions<CloudflareIpRangeOptions>>()
                .Value.EnableBackgroundRefresh.Should()
                .BeFalse();
        }

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Cloudflare:IpRanges:EnableBackgroundRefresh"] = "true",
                    ["Headless:Cloudflare:CachePurge:ZoneId"] = "0123456789abcdef0123456789abcdef",
                    ["Headless:Cloudflare:CachePurge:ApiToken"] = "default-token",
                    ["Headless:Cloudflare:CachePurge:assets:ZoneId"] = "fedcba9876543210fedcba9876543210",
                    ["Headless:Cloudflare:CachePurge:assets:ApiToken"] = "assets-token",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(config);
        services.AddHeadlessCloudflare(cf => cf.UseIpRanges().UseCachePurge().AddNamedZone("assets"));

        using var provider = services.BuildServiceProvider();
        provider
            .GetRequiredService<IOptions<CloudflareIpRangeOptions>>()
            .Value.EnableBackgroundRefresh.Should()
            .BeTrue();
        provider.GetRequiredService<ICloudflareCachePurger>().Should().NotBeNull();
        provider.GetRequiredService<ICloudflareCachePurgerProvider>().GetPurger("assets").Should().NotBeNull();

        // Missing ZoneId reports canonical key on startup validation.
        var invalidServices = new ServiceCollection();
        invalidServices.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        invalidServices.AddHeadlessCloudflare(cf => cf.UseCachePurge());

        using var invalidProvider = invalidServices.BuildServiceProvider();
        var act = () => invalidProvider.GetRequiredService<IAsyncStartupValidator>().ValidateAsync(AbortToken);
        (await act.Should().ThrowAsync<OptionsValidationException>()).WithMessage(
            "*Headless:Cloudflare:CachePurge:ZoneId*"
        );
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
