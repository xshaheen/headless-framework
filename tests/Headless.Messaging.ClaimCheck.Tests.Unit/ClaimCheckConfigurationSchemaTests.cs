// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using Headless.Messaging;
using Headless.Messaging.ClaimCheck;
using Headless.Testing.Tests;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NJsonSchema;

namespace Tests;

public sealed class ClaimCheckConfigurationSchemaTests : TestBase
{
    [Fact]
    public async Task should_validate_claim_check_schema_contents_defaults_and_payloads()
    {
        ClaimCheckOptions.SectionPath.Should().Be("Headless:Messaging:ClaimCheck");

        var schemaPath = Path.Combine(
            _FindRepoRoot(),
            "src",
            "Headless.Messaging.ClaimCheck",
            "ConfigurationSchema.json"
        );
        File.Exists(schemaPath).Should().BeTrue();

        var schemaJson = await File.ReadAllTextAsync(schemaPath, AbortToken);
        using var doc = JsonDocument.Parse(schemaJson);

        var props = doc
            .RootElement.GetProperty("properties")
            .GetProperty("Headless")
            .GetProperty("properties")
            .GetProperty("Messaging")
            .GetProperty("properties")
            .GetProperty("ClaimCheck")
            .GetProperty("properties");

        var cleanupProps = props.GetProperty("Cleanup").GetProperty("properties");
        cleanupProps.GetProperty("Enabled").GetProperty("default").GetBoolean().Should().BeTrue();
        cleanupProps.GetProperty("Interval").GetProperty("default").GetString().Should().Be("01:00:00");

        foreach (var property in props.EnumerateObject())
        {
            property.Value.GetProperty("description").GetString().Should().NotBeNullOrWhiteSpace();
        }

        foreach (var property in cleanupProps.EnumerateObject())
        {
            property.Value.GetProperty("description").GetString().Should().NotBeNullOrWhiteSpace();
        }

        var schema = await JsonSchema.FromJsonAsync(schemaJson, AbortToken);

        schema
            .Validate(
                """
                {
                  "Headless": {
                    "Messaging": {
                      "ClaimCheck": {
                        "Container": "message-bodies",
                        "Retention": "45.00:00:00",
                        "StorageKey": "archive",
                        "Cleanup": {
                          "Enabled": false,
                          "Interval": "02:00:00"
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
            .Validate("""{ "Headless": { "Messaging": { "ClaimCheck": { "Containerr": "message-bodies" } } } }""")
            .Should()
            .NotBeEmpty();

        schema
            .Validate("""{ "Headless": { "Messaging": { "ClaimCheck": { "Retention": "not-a-timespan" } } } }""")
            .Should()
            .NotBeEmpty();
    }

    [Fact]
    public async Task should_bind_claim_check_options_and_report_key_aware_validation_errors_with_parameterless_overload()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Messaging:ClaimCheck:Container"] = "message-bodies",
                    ["Headless:Messaging:ClaimCheck:Retention"] = "45.00:00:00",
                    ["Headless:Messaging:ClaimCheck:StorageKey"] = "archive",
                    ["Headless:Messaging:ClaimCheck:Cleanup:Enabled"] = "false",
                    ["Headless:Messaging:ClaimCheck:Cleanup:Interval"] = "02:00:00",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddHeadlessMessaging(setup =>
        {
            setup.UseInMemory();
            setup.UseInMemoryStorage();
            setup.UseClaimCheck();
        });

        await using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptions<ClaimCheckOptions>>().Value;

        options.Container.Should().Be("message-bodies");
        options.Retention.Should().Be(TimeSpan.FromDays(45));
        options.StorageKey.Should().Be("archive");
        options.Cleanup.Enabled.Should().BeFalse();
        options.Cleanup.Interval.Should().Be(TimeSpan.FromHours(2));

        var invalidConfiguration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Messaging:ClaimCheck:Container"] = "",
                    ["Headless:Messaging:ClaimCheck:Retention"] = "00:00:00",
                }
            )
            .Build();

        var invalidServices = new ServiceCollection();
        invalidServices.AddLogging();
        invalidServices.AddSingleton<IConfiguration>(invalidConfiguration);
        invalidServices.AddHeadlessMessaging(setup =>
        {
            setup.UseInMemory();
            setup.UseInMemoryStorage();
            setup.UseClaimCheck();
        });

        await using var invalidProvider = invalidServices.BuildServiceProvider();
        var act = () => invalidProvider.GetRequiredService<IOptions<ClaimCheckOptions>>().Value;

        act.Should()
            .Throw<OptionsValidationException>()
            .WithMessage("*Headless:Messaging:ClaimCheck:Container*")
            .WithMessage("*Headless:Messaging:ClaimCheck:Retention*");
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
