// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using Amazon;
using Amazon.Runtime;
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
                        "Region": "eu-west-1",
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
                    ["Headless:Messaging:Aws:Region"] = "eu-west-1",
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
        services.AddSingleton<AwsFallbackRegionResolver>(() =>
            throw new InvalidOperationException("A configured region must skip the lookup.")
        );

        await using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptions<AmazonSqsMessagingOptions>>().Value;

        options.Region.Should().Be("eu-west-1");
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
        invalidServices.AddSingleton<AwsFallbackRegionResolver>(() => null);

        await using var invalidProvider = invalidServices.BuildServiceProvider();
        var act = () => invalidProvider.GetRequiredService<IOptions<AmazonSqsMessagingOptions>>().Value;

        act.Should()
            .Throw<OptionsValidationException>()
            .WithMessage("*Headless:Messaging:Aws:Region*")
            .WithMessage("*Headless:Messaging:Aws:ReceiveWaitTime*");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    public async Task should_use_the_sdk_region_lookup_when_configuration_names_no_region(string? region)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal) { ["Headless:Messaging:Aws:Region"] = region }
            )
            .Build();
        var section = configuration.GetSection(AmazonSqsMessagingOptions.SectionPath);
        Action<MessagingSetupBuilder>[] overloads =
        [
            static setup => setup.UseAws(),
            setup => setup.UseAws(section),
            setup => setup.UseAws(options => options.Region = region),
            setup => setup.UseAws((options, _) => options.Region = region),
        ];

        foreach (var useAws in overloads)
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<IConfiguration>(configuration);
            services.AddSingleton<AwsFallbackRegionResolver>(() => "us-west-2");
            services.AddHeadlessMessaging(useAws);

            await using var provider = services.BuildServiceProvider();

            provider.GetRequiredService<IOptions<AmazonSqsMessagingOptions>>().Value.Region.Should().Be("us-west-2");
        }
    }

    [Fact]
    public async Task should_report_a_failed_sdk_region_lookup_with_the_configuration_key()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton<AwsFallbackRegionResolver>(() =>
            throw new AmazonClientException("The specified 'bad region' region is not a valid hostname component.")
        );
        services.AddHeadlessMessaging(static setup => setup.UseAws());

        await using var provider = services.BuildServiceProvider();
        var act = () => provider.GetRequiredService<IOptions<AmazonSqsMessagingOptions>>().Value;

        act.Should().Throw<OptionsValidationException>().WithMessage("*Headless:Messaging:Aws:Region*'bad region'*");
    }

    [Fact]
    public async Task should_take_the_system_name_from_the_region_endpoint_overload()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessMessaging(setup => setup.UseAws(RegionEndpoint.CNNorthWest1));

        await using var provider = services.BuildServiceProvider();

        provider.GetRequiredService<IOptions<AmazonSqsMessagingOptions>>().Value.Region.Should().Be("cn-northwest-1");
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
