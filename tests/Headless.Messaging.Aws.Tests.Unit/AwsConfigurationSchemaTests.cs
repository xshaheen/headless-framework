// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using Amazon;
using Headless.Messaging;
using Headless.Messaging.Aws;
using Headless.Testing.Tests;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NJsonSchema;

namespace Tests;

public sealed class AwsConfigurationSchemaTests : TestBase
{
    [Fact]
    public async Task should_validate_aws_schema_contents_defaults_and_payloads()
    {
        AmazonSqsMessagingOptions.SectionPath.Should().Be("Headless:Messaging:Aws");

        var schemaPath = Path.Combine(_FindRepoRoot(), "src", "Headless.Messaging.Aws", "ConfigurationSchema.json");
        File.Exists(schemaPath).Should().BeTrue();

        var schemaJson = await File.ReadAllTextAsync(schemaPath, AbortToken);
        using var doc = JsonDocument.Parse(schemaJson);

        var props = doc
            .RootElement.GetProperty("properties")
            .GetProperty("Headless")
            .GetProperty("properties")
            .GetProperty("Messaging")
            .GetProperty("properties")
            .GetProperty("Aws")
            .GetProperty("properties");

        props.TryGetProperty("Region", out _).Should().BeFalse();
        props.TryGetProperty("Credentials", out _).Should().BeFalse();
        props.TryGetProperty("CustomHeadersBuilder", out _).Should().BeFalse();

        props.GetProperty("VisibilityTimeout").GetProperty("default").GetString().Should().Be("00:00:30");
        props.GetProperty("ReceiveWaitTime").GetProperty("default").GetString().Should().Be("00:00:05");

        foreach (var property in props.EnumerateObject())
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
                      "Aws": {
                        "SnsServiceUrl": "http://localhost:4566",
                        "SqsServiceUrl": "http://localhost:4566",
                        "VisibilityTimeout": "00:01:00",
                        "ReceiveWaitTime": "00:00:10"
                      }
                    }
                  }
                }
                """
            )
            .Should()
            .BeEmpty();

        schema
            .Validate("""{ "Headless": { "Messaging": { "Aws": { "ReceiveWaitTimee": "00:00:10" } } } }""")
            .Should()
            .NotBeEmpty();

        schema
            .Validate("""{ "Headless": { "Messaging": { "Aws": { "VisibilityTimeout": "not-a-timespan" } } } }""")
            .Should()
            .NotBeEmpty();
    }

    [Fact]
    public async Task should_bind_aws_options_and_report_key_aware_validation_errors_with_parameterless_overload()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Messaging:Aws:SnsServiceUrl"] = "http://localhost:4566",
                    ["Headless:Messaging:Aws:SqsServiceUrl"] = "http://localhost:4566",
                    ["Headless:Messaging:Aws:VisibilityTimeout"] = "00:02:00",
                    ["Headless:Messaging:Aws:ReceiveWaitTime"] = "00:00:10",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddHeadlessMessaging(setup =>
        {
            setup.UseInMemoryStorage();
            setup.UseAws();
        });
        services.Configure<AmazonSqsMessagingOptions>(options => options.Region = RegionEndpoint.USEast1);

        await using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptions<AmazonSqsMessagingOptions>>().Value;

        options.SnsServiceUrl.Should().Be("http://localhost:4566");
        options.SqsServiceUrl.Should().Be("http://localhost:4566");
        options.VisibilityTimeout.Should().Be(TimeSpan.FromMinutes(2));
        options.ReceiveWaitTime.Should().Be(TimeSpan.FromSeconds(10));

        var invalidConfiguration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Messaging:Aws:ReceiveWaitTime"] = "00:00:25",
                }
            )
            .Build();

        var invalidServices = new ServiceCollection();
        invalidServices.AddLogging();
        invalidServices.AddSingleton<IConfiguration>(invalidConfiguration);
        invalidServices.AddHeadlessMessaging(setup =>
        {
            setup.UseInMemoryStorage();
            setup.UseAws();
        });

        await using var invalidProvider = invalidServices.BuildServiceProvider();
        var act = () => invalidProvider.GetRequiredService<IOptions<AmazonSqsMessagingOptions>>().Value;

        act.Should()
            .Throw<OptionsValidationException>()
            .WithMessage("*Headless:Messaging:Aws:Region*")
            .WithMessage("*Headless:Messaging:Aws:ReceiveWaitTime*");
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
