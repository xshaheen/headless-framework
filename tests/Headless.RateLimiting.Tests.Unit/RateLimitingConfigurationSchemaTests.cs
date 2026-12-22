// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using Headless.Caching;
using Headless.RateLimiting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NJsonSchema;

namespace Tests;

public sealed class RateLimitingConfigurationSchemaTests
{
    private readonly string _repoRoot = _FindRepoRoot();

    [Fact]
    public async Task should_validate_rate_limiting_schema_and_payloads()
    {
        AttemptLimiterOptions.SectionPath.Should().Be("Headless:RateLimiting");

        var schemaPath = Path.Combine(_repoRoot, "src", "Headless.RateLimiting", "ConfigurationSchema.json");
        File.Exists(schemaPath).Should().BeTrue();

        var schemaJson = await File.ReadAllTextAsync(schemaPath, TestContext.Current.CancellationToken);
        using var doc = JsonDocument.Parse(schemaJson);

        var props = doc
            .RootElement.GetProperty("properties")
            .GetProperty("Headless")
            .GetProperty("properties")
            .GetProperty("RateLimiting")
            .GetProperty("properties");

        props.GetProperty("KeyPrefix").GetProperty("default").GetString().Should().Be("attempts");

        foreach (var property in props.EnumerateObject())
        {
            property.Value.GetProperty("description").GetString().Should().NotBeNullOrWhiteSpace(property.Name);
        }

        var quotaSchema = props.GetProperty("Purposes").GetProperty("additionalProperties");
        quotaSchema.GetProperty("additionalProperties").GetBoolean().Should().BeFalse();

        var quotaProps = quotaSchema.GetProperty("properties");
        quotaProps.GetProperty("Limit").GetProperty("type").GetString().Should().Be("integer");
        quotaProps.GetProperty("Limit").GetProperty("description").GetString().Should().NotBeNullOrWhiteSpace();
        quotaProps.GetProperty("Window").GetProperty("type").GetString().Should().Be("string");
        quotaProps.GetProperty("Window").GetProperty("description").GetString().Should().NotBeNullOrWhiteSpace();
        quotaProps.GetProperty("Lockout").GetProperty("description").GetString().Should().NotBeNullOrWhiteSpace();

        var schema = await JsonSchema.FromJsonAsync(schemaJson, TestContext.Current.CancellationToken);

        schema
            .Validate(
                """
                {
                  "Headless": {
                    "RateLimiting": {
                      "SubjectKey": "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=",
                      "KeyPrefix": "app-attempts",
                      "CacheName": "redis-limits",
                      "Purposes": {
                        "otp.verify": {
                          "Limit": 5,
                          "Window": "00:10:00",
                          "Lockout": "00:15:00"
                        }
                      },
                      "security": {
                        "SubjectKey": "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=",
                        "CacheName": "security-limits"
                      }
                    }
                  }
                }
                """
            )
            .Should()
            .BeEmpty();

        schema.Validate("""{ "Headless": { "RateLimiting": { "SubjectKeyTypo": "abc" } } }""").Should().NotBeEmpty();

        schema
            .Validate(
                """
                {
                  "Headless": {
                    "RateLimiting": {
                      "Purposes": {
                        "otp.verify": { "LimitTypo": 5 }
                      }
                    }
                  }
                }
                """
            )
            .Should()
            .NotBeEmpty();

        schema
            .Validate(
                """
                {
                  "Headless": {
                    "RateLimiting": {
                      "Purposes": {
                        "otp.verify": { "Limit": "five", "Window": 123 }
                      }
                    }
                  }
                }
                """
            )
            .Should()
            .NotBeEmpty();
    }

    [Fact]
    public void should_bind_attempt_limiter_options_via_parameterless_add_attempt_limiter()
    {
        var key = Convert.ToBase64String(new byte[AttemptLimiterOptions.MinSubjectKeyBytes]);
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:RateLimiting:SubjectKey"] = key,
                    ["Headless:RateLimiting:KeyPrefix"] = "auth-attempts",
                    ["Headless:RateLimiting:Purposes:otp.verify:Limit"] = "5",
                    ["Headless:RateLimiting:Purposes:otp.verify:Window"] = "00:10:00",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddHeadlessCaching(static setup => setup.UseInMemory());
        services.AddAttemptLimiter();

        using var provider = services.BuildServiceProvider();

        var options = provider.GetRequiredService<IOptions<AttemptLimiterOptions>>().Value;
        options.SubjectKey.Should().Be(key);
        options.KeyPrefix.Should().Be("auth-attempts");
        options.Purposes["otp.verify"].Limit.Should().Be(5);
        options.Purposes["otp.verify"].Window.Should().Be(TimeSpan.FromMinutes(10));
    }

    [Fact]
    public void should_report_configuration_key_when_parameterless_attempt_limiter_options_are_invalid()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:RateLimiting:SubjectKey"] = "too-short",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddHeadlessCaching(static setup => setup.UseInMemory());
        services.AddAttemptLimiter();

        using var provider = services.BuildServiceProvider();

        var act = () => provider.GetRequiredService<IOptions<AttemptLimiterOptions>>().Value;
        act.Should()
            .Throw<OptionsValidationException>()
            .Which.Failures.Should()
            .Contain(static f => f.Contains("Headless:RateLimiting:SubjectKey", StringComparison.Ordinal));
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
