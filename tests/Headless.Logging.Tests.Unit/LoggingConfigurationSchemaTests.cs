// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using Headless.Logging;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NJsonSchema;

namespace Tests;

public sealed class LoggingConfigurationSchemaTests
{
    private static readonly string _RepoRoot = _FindRepoRoot();

    [Fact]
    public async Task should_validate_logging_schema_contents_defaults_and_payloads()
    {
        HeadlessLoggingOptions.SectionPath.Should().Be("Headless:Logging");

        var schemaPath = Path.Combine(_RepoRoot, "src", "Headless.Logging", "ConfigurationSchema.json");
        File.Exists(schemaPath).Should().BeTrue();

        var schemaJson = await File.ReadAllTextAsync(schemaPath, TestContext.Current.CancellationToken);
        using var doc = JsonDocument.Parse(schemaJson);

        // Must not overwrite standard Microsoft Logging section.
        doc.RootElement.GetProperty("properties").TryGetProperty("Logging", out _).Should().BeFalse();

        var props = doc
            .RootElement.GetProperty("properties")
            .GetProperty("Headless")
            .GetProperty("properties")
            .GetProperty("Logging")
            .GetProperty("properties");

        props.GetProperty("MaxHeaderLength").GetProperty("default").GetInt32().Should().Be(512);

        foreach (var property in props.EnumerateObject())
        {
            property.Value.GetProperty("description").GetString().Should().NotBeNullOrWhiteSpace();
        }

        var schema = await JsonSchema.FromJsonAsync(schemaJson, TestContext.Current.CancellationToken);

        schema
            .Validate("""{ "Headless": { "Logging": { "ConsoleFormat": "Json", "MaxHeaderLength": 256 } } }""")
            .Should()
            .BeEmpty();

        schema.Validate("""{ "Headless": { "Logging": { "MaxHeaderLengthh": 256 } } }""").Should().NotBeEmpty();
        schema.Validate("""{ "Headless": { "Logging": { "ConsoleFormat": "Xml" } } }""").Should().NotBeEmpty();
    }

    [Fact]
    public void should_bind_headless_logging_from_canonical_section_when_options_omitted()
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.Configuration.AddInMemoryCollection(
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["Headless:Logging:ConsoleFormat"] = "Json",
                ["Headless:Logging:MaxHeaderLength"] = "128",
            }
        );

        builder.AddHeadlessLogging();

        using var host = builder.Build();
        var options = host.Services.GetRequiredService<HeadlessLoggingOptions>();
        options.ConsoleFormat.Should().Be(HeadlessConsoleFormat.Json);
        options.MaxHeaderLength.Should().Be(128);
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
