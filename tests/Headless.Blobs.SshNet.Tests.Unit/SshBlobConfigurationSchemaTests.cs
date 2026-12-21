// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using Headless.Blobs;
using Headless.Blobs.SshNet;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NJsonSchema;
using Renci.SshNet;

namespace Tests;

public sealed class SshBlobConfigurationSchemaTests
{
    [Fact]
    public async Task should_validate_ssh_blob_schema_contents_defaults_and_payloads()
    {
        SshBlobStorageOptions.SectionPath.Should().Be("Headless:Blobs:SshNet");

        var schemaPath = Path.Combine(_FindRepoRoot(), "src", "Headless.Blobs.SshNet", "ConfigurationSchema.json");
        File.Exists(schemaPath).Should().BeTrue();

        var schemaJson = await File.ReadAllTextAsync(schemaPath, TestContext.Current.CancellationToken);
        using var doc = JsonDocument.Parse(schemaJson);

        var props = doc
            .RootElement.GetProperty("properties")
            .GetProperty("Headless")
            .GetProperty("properties")
            .GetProperty("Blobs")
            .GetProperty("properties")
            .GetProperty("SshNet")
            .GetProperty("properties");

        props.TryGetProperty("PrivateKey", out _).Should().BeFalse();
        props.GetProperty("ProxyType").GetProperty("default").GetString().Should().Be("None");
        props.GetProperty("MaxConcurrentOperations").GetProperty("default").GetInt32().Should().Be(4);
        props.GetProperty("MaxPoolSize").GetProperty("default").GetInt32().Should().Be(4);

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
                    "Blobs": {
                      "SshNet": {
                        "ConnectionString": "sftp://user:pass@host:22/uploads",
                        "ProxyType": "Http",
                        "MaxPoolSize": 8
                      }
                    }
                  }
                }
                """
            )
            .Should()
            .BeEmpty();

        schema
            .Validate(
                """
                {
                  "Headless": {
                    "Blobs": {
                      "SshNet": {
                        "partner": {
                          "ConnectionString": "sftp://u:p@partner:22/drop",
                          "ProxyType": "Socks5"
                        }
                      }
                    }
                  }
                }
                """
            )
            .Should()
            .BeEmpty();

        schema.Validate("""{ "Headless": { "Blobs": { "SshNet": { "MaxPoolSizee": 8 } } } }""").Should().NotBeEmpty();

        schema
            .Validate("""{ "Headless": { "Blobs": { "SshNet": { "partner": { "MaxPoolSizee": 8 } } } } }""")
            .Should()
            .NotBeEmpty();

        schema
            .Validate("""{ "Headless": { "Blobs": { "SshNet": { "ProxyType": "InvalidProxy" } } } }""")
            .Should()
            .NotBeEmpty();
    }

    [Fact]
    public void should_bind_default_and_named_sections_via_parameterless_use_ssh_without_inheriting_defaults()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Blobs:SshNet:ConnectionString"] = "sftp://u:p@default:22/root",
                    ["Headless:Blobs:SshNet:ProxyType"] = "Http",
                    ["Headless:Blobs:SshNet:MaxPoolSize"] = "8",
                    ["Headless:Blobs:SshNet:partner:ConnectionString"] = "sftp://u:p@partner:22/root",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddHeadlessBlobs(static blobs =>
        {
            blobs.UseSsh();
            blobs.AddNamed("partner", static i => i.UseSsh());
        });

        using var provider = services.BuildServiceProvider();
        var monitor = provider.GetRequiredService<IOptionsMonitor<SshBlobStorageOptions>>();

        var defaultOptions = monitor.CurrentValue;
        defaultOptions.ConnectionString.Should().Be("sftp://u:p@default:22/root");
        defaultOptions.ProxyType.Should().Be(ProxyTypes.Http);
        defaultOptions.MaxPoolSize.Should().Be(8);

        var partnerOptions = monitor.Get("partner");
        partnerOptions.ConnectionString.Should().Be("sftp://u:p@partner:22/root");
        partnerOptions.ProxyType.Should().Be(ProxyTypes.None);
        partnerOptions.MaxPoolSize.Should().Be(4);
    }

    [Fact]
    public void should_report_configuration_key_when_parameterless_ssh_blob_options_are_invalid()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Blobs:SshNet:MaxPoolSize"] = "4",
                    ["Headless:Blobs:SshNet:partner:MaxPoolSize"] = "4",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddHeadlessBlobs(static blobs =>
        {
            blobs.UseSsh();
            blobs.AddNamed("partner", static i => i.UseSsh());
        });

        using var provider = services.BuildServiceProvider();
        var monitor = provider.GetRequiredService<IOptionsMonitor<SshBlobStorageOptions>>();

        var defaultAct = () => monitor.CurrentValue;
        defaultAct
            .Should()
            .Throw<OptionsValidationException>()
            .Which.Failures.Should()
            .Contain(static failure =>
                failure.Contains("Headless:Blobs:SshNet:ConnectionString", StringComparison.Ordinal)
            );

        var namedAct = () => monitor.Get("partner");
        namedAct
            .Should()
            .Throw<OptionsValidationException>()
            .Which.Failures.Should()
            .Contain(static failure =>
                failure.Contains("Headless:Blobs:SshNet:partner:ConnectionString", StringComparison.Ordinal)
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
