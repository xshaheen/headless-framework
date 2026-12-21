// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using Headless.IpGeolocation;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NJsonSchema;

namespace Tests;

public sealed class MaxMindConfigurationSchemaTests
{
    private static readonly string _RepoRoot = _FindRepoRoot();

    [Fact]
    public async Task should_validate_maxmind_schema_contents_defaults_and_payloads()
    {
        MaxMindOptions.SectionPath.Should().Be("Headless:IpGeolocation:MaxMind");

        var schemaPath = Path.Combine(_RepoRoot, "src", "Headless.IpGeolocation.MaxMind", "ConfigurationSchema.json");
        File.Exists(schemaPath).Should().BeTrue();

        var schemaJson = await File.ReadAllTextAsync(schemaPath, TestContext.Current.CancellationToken);
        using var doc = JsonDocument.Parse(schemaJson);

        var props = doc
            .RootElement.GetProperty("properties")
            .GetProperty("Headless")
            .GetProperty("properties")
            .GetProperty("IpGeolocation")
            .GetProperty("properties")
            .GetProperty("MaxMind")
            .GetProperty("properties");

        props.GetProperty("LocationEditionId").GetProperty("default").GetString().Should().Be("GeoLite2-City");
        props.GetProperty("AsnEditionId").GetProperty("default").GetString().Should().Be("GeoLite2-ASN");
        props.GetProperty("UpdateCheckInterval").GetProperty("default").GetString().Should().Be("12:00:00");
        props.GetProperty("RetryDelay").GetProperty("default").GetString().Should().Be("00:30:00");
        props.GetProperty("DownloadTimeout").GetProperty("default").GetString().Should().Be("00:10:00");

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
                    "IpGeolocation": {
                      "MaxMind": {
                        "DatabaseDirectory": "/var/lib/maxmind",
                        "Locales": [ "en", "ar" ],
                        "UpdateCheckInterval": "06:00:00"
                      }
                    }
                  }
                }
                """
            )
            .Should()
            .BeEmpty();

        schema
            .Validate("""{ "Headless": { "IpGeolocation": { "MaxMind": { "DatabaseDirectoryy": "/tmp" } } } }""")
            .Should()
            .NotBeEmpty();
    }

    [Fact]
    public void should_bind_maxmind_from_canonical_section_and_report_key_on_validation_error()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:IpGeolocation:MaxMind:DatabaseDirectory"] = "/var/lib/maxmind",
                    ["Headless:IpGeolocation:MaxMind:Locales:0"] = "ar",
                    ["Headless:IpGeolocation:MaxMind:Locales:1"] = "en",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(config);
        services.AddHeadlessIpGeolocation(geo => geo.UseMaxMind());

        using (var provider = services.BuildServiceProvider())
        {
            var options = provider.GetRequiredService<IOptions<MaxMindOptions>>().Value;
            options.DatabaseDirectory.Should().Be("/var/lib/maxmind");
            options.Locales.Should().ContainInOrder("ar", "en");
        }

        var invalidServices = new ServiceCollection();
        invalidServices.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        invalidServices.AddHeadlessIpGeolocation(geo => geo.UseMaxMind());

        using var invalidProvider = invalidServices.BuildServiceProvider();
        var act = () => invalidProvider.GetRequiredService<IOptions<MaxMindOptions>>().Value;
        act.Should()
            .Throw<OptionsValidationException>()
            .WithMessage("*Headless:IpGeolocation:MaxMind:DatabaseDirectory*");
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
