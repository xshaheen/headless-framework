// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using Headless.Api;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NJsonSchema;

namespace Tests;

public sealed class UserAgentConfigurationSchemaTests
{
    private static readonly string _RepoRoot = _FindRepoRoot();

    [Fact]
    public async Task should_validate_user_agent_schema_contents_defaults_and_payloads()
    {
        UserAgentParserOptions.SectionPath.Should().Be("Headless:Api:UserAgent");

        var schemaPath = Path.Combine(_RepoRoot, "src", "Headless.Api.UserAgent", "ConfigurationSchema.json");
        File.Exists(schemaPath).Should().BeTrue();

        var schemaJson = await File.ReadAllTextAsync(schemaPath, TestContext.Current.CancellationToken);
        using var doc = JsonDocument.Parse(schemaJson);

        var props = doc
            .RootElement.GetProperty("properties")
            .GetProperty("Headless")
            .GetProperty("properties")
            .GetProperty("Api")
            .GetProperty("properties")
            .GetProperty("UserAgent")
            .GetProperty("properties");

        props.GetProperty("MaxEntries").GetProperty("default").GetInt32().Should().Be(1000);
        props.GetProperty("MaxUserAgentLength").GetProperty("default").GetInt32().Should().Be(512);
        props.GetProperty("SlidingExpiration").GetProperty("default").GetString().Should().Be("06:00:00");
        props.GetProperty("Duration").GetProperty("default").GetString().Should().Be("1.00:00:00");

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
                    "Api": {
                      "UserAgent": {
                        "MaxEntries": 2000,
                        "SlidingExpiration": "02:00:00",
                        "Duration": "12:00:00",
                        "MaxUserAgentLength": 1024
                      }
                    }
                  }
                }
                """
            )
            .Should()
            .BeEmpty();

        schema.Validate("""{ "Headless": { "Api": { "UserAgent": { "MaxEntriess": 10 } } } }""").Should().NotBeEmpty();
    }

    [Fact]
    public void should_bind_user_agent_from_canonical_section_and_work_on_bare_di()
    {
        // Bare DI without IConfiguration works with defaults.
        var bareServices = new ServiceCollection();
        bareServices.AddHeadlessUserAgentParser();

        using (var bareProvider = bareServices.BuildServiceProvider())
        {
            bareProvider.GetRequiredService<IOptions<UserAgentParserOptions>>().Value.MaxEntries.Should().Be(1000);
        }

        // With IConfiguration, binds section.
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Api:UserAgent:MaxEntries"] = "250",
                    ["Headless:Api:UserAgent:MaxUserAgentLength"] = "256",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(config);
        services.AddHeadlessUserAgentParser();

        using (var provider = services.BuildServiceProvider())
        {
            var options = provider.GetRequiredService<IOptions<UserAgentParserOptions>>().Value;
            options.MaxEntries.Should().Be(250);
            options.MaxUserAgentLength.Should().Be(256);
        }

        // Invalid value reports canonical key.
        var invalidConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal) { ["Headless:Api:UserAgent:MaxEntries"] = "0" }
            )
            .Build();

        var invalidServices = new ServiceCollection();
        invalidServices.AddSingleton<IConfiguration>(invalidConfig);
        invalidServices.AddHeadlessUserAgentParser();

        using var invalidProvider = invalidServices.BuildServiceProvider();
        var act = () => invalidProvider.GetRequiredService<IOptions<UserAgentParserOptions>>().Value;
        act.Should().Throw<OptionsValidationException>().WithMessage("*Headless:Api:UserAgent:MaxEntries*");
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
