// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using Headless.Blobs;
using Headless.Blobs.FileSystem;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NJsonSchema;

namespace Tests;

public sealed class FileSystemBlobConfigurationSchemaTests
{
    [Fact]
    public async Task should_validate_filesystem_blob_schema_contents_and_payloads()
    {
        FileSystemBlobStorageOptions.SectionPath.Should().Be("Headless:Blobs:FileSystem");

        var schemaPath = Path.Combine(_FindRepoRoot(), "src", "Headless.Blobs.FileSystem", "ConfigurationSchema.json");
        File.Exists(schemaPath).Should().BeTrue();

        var schemaJson = await File.ReadAllTextAsync(schemaPath, TestContext.Current.CancellationToken);
        using var doc = JsonDocument.Parse(schemaJson);

        var props = doc
            .RootElement.GetProperty("properties")
            .GetProperty("Headless")
            .GetProperty("properties")
            .GetProperty("Blobs")
            .GetProperty("properties")
            .GetProperty("FileSystem")
            .GetProperty("properties");

        props.GetProperty("BaseDirectoryPath").GetProperty("description").GetString().Should().NotBeNullOrWhiteSpace();

        var schema = await JsonSchema.FromJsonAsync(schemaJson, TestContext.Current.CancellationToken);

        schema
            .Validate("""{ "Headless": { "Blobs": { "FileSystem": { "BaseDirectoryPath": "/data/blobs" } } } }""")
            .Should()
            .BeEmpty();

        schema
            .Validate(
                """{ "Headless": { "Blobs": { "FileSystem": { "scratch": { "BaseDirectoryPath": "/data/scratch" } } } } }"""
            )
            .Should()
            .BeEmpty();

        schema
            .Validate("""{ "Headless": { "Blobs": { "FileSystem": { "BaseDir": "/data/blobs" } } } }""")
            .Should()
            .NotBeEmpty();

        schema
            .Validate(
                """{ "Headless": { "Blobs": { "FileSystem": { "scratch": { "BaseDir": "/data/scratch" } } } } }"""
            )
            .Should()
            .NotBeEmpty();
    }

    [Fact]
    public void should_bind_default_and_named_sections_via_parameterless_use_filesystem_without_inheriting_defaults()
    {
        var defaultDir = Path.Combine(Path.GetTempPath(), "headless-blobs-default");
        var namedDir = Path.Combine(Path.GetTempPath(), "headless-blobs-scratch");

        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Blobs:FileSystem:BaseDirectoryPath"] = defaultDir,
                    ["Headless:Blobs:FileSystem:scratch:BaseDirectoryPath"] = namedDir,
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddHeadlessBlobs(static blobs =>
        {
            blobs.UseFileSystem();
            blobs.AddNamed("scratch", static i => i.UseFileSystem());
        });

        using var provider = services.BuildServiceProvider();
        var monitor = provider.GetRequiredService<IOptionsMonitor<FileSystemBlobStorageOptions>>();

        monitor.CurrentValue.BaseDirectoryPath.Should().Be(defaultDir);
        monitor.Get("scratch").BaseDirectoryPath.Should().Be(namedDir);
    }

    [Fact]
    public void should_report_configuration_key_when_parameterless_filesystem_blob_options_are_invalid()
    {
        var defaultDir = Path.Combine(Path.GetTempPath(), "headless-blobs-default");

        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Blobs:FileSystem:BaseDirectoryPath"] = "relative/path",
                    ["Headless:Blobs:FileSystem:scratch:BaseDirectoryPath"] = "",
                    ["Headless:Blobs:FileSystem:valid:BaseDirectoryPath"] = defaultDir,
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddHeadlessBlobs(static blobs =>
        {
            blobs.UseFileSystem();
            blobs.AddNamed("scratch", static i => i.UseFileSystem());
            blobs.AddNamed("unconfigured", static i => i.UseFileSystem());
        });

        using var provider = services.BuildServiceProvider();
        var monitor = provider.GetRequiredService<IOptionsMonitor<FileSystemBlobStorageOptions>>();

        var defaultAct = () => monitor.CurrentValue;
        defaultAct
            .Should()
            .Throw<OptionsValidationException>()
            .Which.Failures.Should()
            .Contain(static failure =>
                failure.Contains("Headless:Blobs:FileSystem:BaseDirectoryPath", StringComparison.Ordinal)
            );

        var namedAct = () => monitor.Get("scratch");
        namedAct
            .Should()
            .Throw<OptionsValidationException>()
            .Which.Failures.Should()
            .Contain(static failure =>
                failure.Contains("Headless:Blobs:FileSystem:scratch:BaseDirectoryPath", StringComparison.Ordinal)
            );

        // Named instance never inherits default section even when missing its own path.
        var unconfiguredAct = () => monitor.Get("unconfigured");
        unconfiguredAct
            .Should()
            .Throw<OptionsValidationException>()
            .Which.Failures.Should()
            .Contain(static failure =>
                failure.Contains("Headless:Blobs:FileSystem:unconfigured:BaseDirectoryPath", StringComparison.Ordinal)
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
