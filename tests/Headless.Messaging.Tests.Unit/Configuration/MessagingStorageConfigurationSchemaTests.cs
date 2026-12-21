// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using FluentValidation;
using Headless.Messaging;
using Headless.Testing.Tests;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NJsonSchema;

namespace Tests.Configuration;

public sealed class MessagingStorageConfigurationSchemaTests : TestBase
{
    [Fact]
    public async Task should_validate_messaging_storage_schema_contents_defaults_and_payloads()
    {
        MessagingStorageOptions.SectionPath.Should().Be("Headless:Messaging:Storage");

        var schemaPath = Path.Combine(_FindRepoRoot(), "src", "Headless.Messaging", "ConfigurationSchema.json");
        File.Exists(schemaPath).Should().BeTrue();

        var schemaJson = await File.ReadAllTextAsync(schemaPath, AbortToken);
        using var doc = JsonDocument.Parse(schemaJson);

        var props = doc
            .RootElement.GetProperty("properties")
            .GetProperty("Headless")
            .GetProperty("properties")
            .GetProperty("Messaging")
            .GetProperty("properties")
            .GetProperty("Storage")
            .GetProperty("properties");

        props.GetProperty("Schema").GetProperty("default").GetString().Should().Be("headless");

        foreach (var property in props.EnumerateObject())
        {
            property.Value.GetProperty("description").GetString().Should().NotBeNullOrWhiteSpace();
        }

        var schema = await JsonSchema.FromJsonAsync(schemaJson, AbortToken);

        schema
            .Validate("""{ "Headless": { "Messaging": { "Storage": { "Schema": "outbox" } } } }""")
            .Should()
            .BeEmpty();

        schema
            .Validate("""{ "Headless": { "Messaging": { "Storage": { "Schemaa": "outbox" } } } }""")
            .Should()
            .NotBeEmpty();

        schema.Validate("""{ "Headless": { "Messaging": { "Storage": { "Schema": 123 } } } }""").Should().NotBeEmpty();
    }

    [Fact]
    public async Task should_bind_storage_options_and_report_key_aware_validation_errors_with_parameterless_overload()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Messaging:Storage:Schema"] = "custom_messaging",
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
            setup.ConfigureStorage();
        });

        await using var provider = services.BuildServiceProvider();
        provider.GetRequiredService<IOptions<MessagingStorageOptions>>().Value.Schema.Should().Be("custom_messaging");

        var invalidConfiguration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal) { ["Headless:Messaging:Storage:Schema"] = "" }
            )
            .Build();

        var invalidServices = new ServiceCollection();
        invalidServices.AddLogging();
        invalidServices.AddSingleton<IConfiguration>(invalidConfiguration);
        invalidServices.AddOptions<MessagingStorageOptions, _NonEmptySchemaValidator>();
        invalidServices.AddHeadlessMessaging(setup =>
        {
            setup.UseInMemory();
            setup.UseInMemoryStorage();
            setup.ConfigureStorage();
        });

        await using var invalidProvider = invalidServices.BuildServiceProvider();
        var act = () => invalidProvider.GetRequiredService<IOptions<MessagingStorageOptions>>().Value;

        act.Should().Throw<OptionsValidationException>().WithMessage("*Headless:Messaging:Storage:Schema*");
    }

    private sealed class _NonEmptySchemaValidator : AbstractValidator<MessagingStorageOptions>
    {
        public _NonEmptySchemaValidator()
        {
            RuleFor(x => x.Schema).NotEmpty();
        }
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
