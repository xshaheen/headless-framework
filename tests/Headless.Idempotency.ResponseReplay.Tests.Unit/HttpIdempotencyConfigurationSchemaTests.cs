// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using Headless.Idempotency;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NJsonSchema;

namespace Tests;

public sealed class HttpIdempotencyConfigurationSchemaTests
{
    private readonly string _repoRoot = _FindRepoRoot();

    [Fact]
    public async Task should_validate_http_idempotency_schema_and_payloads()
    {
        HttpIdempotencyOptions.SectionPath.Should().Be("Headless:Idempotency:ResponseReplay");

        var schemaPath = Path.Combine(
            _repoRoot,
            "src",
            "Headless.Idempotency.ResponseReplay",
            "ConfigurationSchema.json"
        );
        File.Exists(schemaPath).Should().BeTrue();

        var schemaJson = await File.ReadAllTextAsync(schemaPath, TestContext.Current.CancellationToken);
        using var doc = JsonDocument.Parse(schemaJson);

        var props = doc
            .RootElement.GetProperty("properties")
            .GetProperty("Headless")
            .GetProperty("properties")
            .GetProperty("Idempotency")
            .GetProperty("properties")
            .GetProperty("ResponseReplay")
            .GetProperty("properties");

        // Runtime-only delegate callbacks must be excluded from JSON schema.
        props.TryGetProperty("ShouldCacheResponse", out _).Should().BeFalse();
        props.TryGetProperty("ShouldApply", out _).Should().BeFalse();
        props.TryGetProperty("KeyDeriver", out _).Should().BeFalse();
        props.TryGetProperty("RequestFingerprint", out _).Should().BeFalse();
        props.TryGetProperty("TransformReplayedResponse", out _).Should().BeFalse();

        props.GetProperty("HeaderName").GetProperty("default").GetString().Should().Be("Idempotency-Key");
        props.GetProperty("Retention").GetProperty("default").GetString().Should().Be("1.00:00:00");
        props.GetProperty("MismatchStatusCode").GetProperty("default").GetInt32().Should().Be(422);
        props.GetProperty("InFlightStrategy").GetProperty("default").GetString().Should().Be("Reject");
        props.GetProperty("KeyRequired").GetProperty("default").GetBoolean().Should().BeFalse();
        props.GetProperty("RequireUserIdentity").GetProperty("default").GetBoolean().Should().BeTrue();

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
                      "ResponseReplay": {
                        "HeaderName": "X-Idempotency-Key",
                        "KeyRequired": true,
                        "RequireUserIdentity": false,
                        "InFlightStrategy": "WaitAndReplay",
                        "InFlightLockTimeout": "00:00:15",
                        "OversizeBehavior": "PassThrough",
                        "OnStoreError": "Throw",
                        "MismatchStatusCode": 409,
                        "Methods": ["POST", "PUT"],
                        "ReplayHeaderAllowlist": ["Content-Type", "ETag"]
                      }
                    }
                  }
                }
                """
            )
            .Should()
            .BeEmpty();

        schema
            .Validate("""{ "Headless": { "Idempotency": { "ResponseReplay": { "HeaderNameTypo": "x" } } } }""")
            .Should()
            .NotBeEmpty();

        schema
            .Validate("""{ "Headless": { "Idempotency": { "ResponseReplay": { "InFlightStrategy": "Bogus" } } } }""")
            .Should()
            .NotBeEmpty();
    }

    [Fact]
    public void should_bind_http_idempotency_options_via_parameterless_overload()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Idempotency:ResponseReplay:HeaderName"] = "X-Idem-Key",
                    ["Headless:Idempotency:ResponseReplay:KeyRequired"] = "true",
                    ["Headless:Idempotency:ResponseReplay:MismatchStatusCode"] = "409",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddHeadlessHttpIdempotency();

        using var provider = services.BuildServiceProvider();

        var options = provider.GetRequiredService<IOptions<HttpIdempotencyOptions>>().Value;
        options.HeaderName.Should().Be("X-Idem-Key");
        options.KeyRequired.Should().BeTrue();
        options.MismatchStatusCode.Should().Be(409);
    }

    [Fact]
    public void should_report_configuration_key_when_parameterless_http_idempotency_options_are_invalid()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Idempotency:ResponseReplay:MismatchStatusCode"] = "500",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddHeadlessHttpIdempotency();

        using var provider = services.BuildServiceProvider();

        var act = () => provider.GetRequiredService<IOptions<HttpIdempotencyOptions>>().Value;
        act.Should()
            .Throw<OptionsValidationException>()
            .Which.Failures.Should()
            .Contain(static f =>
                f.Contains("Headless:Idempotency:ResponseReplay:MismatchStatusCode", StringComparison.Ordinal)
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
