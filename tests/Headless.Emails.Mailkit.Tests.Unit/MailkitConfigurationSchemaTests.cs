// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics;
using System.IO.Compression;
using System.Text.Json;
using Headless.Emails.Mailkit;
using NJsonSchema;

namespace Tests;

public sealed class MailkitConfigurationSchemaTests : IDisposable
{
    private readonly string _repoRoot = _FindRepoRoot();
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"headless-mailkit-schema-{Guid.NewGuid():N}");

    public MailkitConfigurationSchemaTests()
    {
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task should_validate_mailkit_schema_contents_defaults_and_payloads()
    {
        MailkitSmtpOptions.SectionPath.Should().Be("Headless:Emails:Mailkit");

        var schemaPath = Path.Combine(_repoRoot, "src", "Headless.Emails.Mailkit", "ConfigurationSchema.json");
        File.Exists(schemaPath).Should().BeTrue();

        var schemaJson = await File.ReadAllTextAsync(schemaPath, TestContext.Current.CancellationToken);
        using var doc = JsonDocument.Parse(schemaJson);

        var mailkitSection = doc
            .RootElement.GetProperty("properties")
            .GetProperty("Headless")
            .GetProperty("properties")
            .GetProperty("Emails")
            .GetProperty("properties")
            .GetProperty("Mailkit");

        var props = mailkitSection.GetProperty("properties");

        // Computed read-only property must be omitted.
        props.TryGetProperty("HasCredentials", out _).Should().BeFalse();

        // Bindable properties carry expected defaults, enum values, and XML descriptions.
        props.GetProperty("Port").GetProperty("default").GetInt32().Should().Be(587);
        props.GetProperty("MaxPoolSize").GetProperty("default").GetInt32().Should().Be(10);
        props.GetProperty("Timeout").GetProperty("default").GetString().Should().Be("00:00:30");
        props.GetProperty("IdleProbeThreshold").GetProperty("default").GetString().Should().Be("00:00:30");
        props.GetProperty("SocketOptions").GetProperty("default").GetString().Should().Be("StartTls");

        var enumValues = props
            .GetProperty("SocketOptions")
            .GetProperty("enum")
            .EnumerateArray()
            .Select(static x => x.GetString())
            .ToArray();
        enumValues.Should().BeEquivalentTo(["None", "Auto", "SslOnConnect", "StartTls", "StartTlsWhenAvailable"]);

        foreach (var property in props.EnumerateObject())
        {
            property.Value.GetProperty("description").GetString().Should().NotBeNullOrWhiteSpace();
        }

        var schema = await JsonSchema.FromJsonAsync(schemaJson, TestContext.Current.CancellationToken);

        // (a) Valid default section
        schema
            .Validate(
                """
                {
                  "Headless": {
                    "Emails": {
                      "Mailkit": {
                        "Server": "smtp.example.com",
                        "Port": 587,
                        "User": "user@example.com",
                        "Password": null,
                        "SocketOptions": "StartTls",
                        "Timeout": "00:00:45",
                        "MaxPoolSize": 15,
                        "IdleProbeThreshold": "00:00:00"
                      }
                    }
                  }
                }
                """
            )
            .Should()
            .BeEmpty();

        // (b) Valid named sender sub-section
        schema
            .Validate(
                """
                {
                  "Headless": {
                    "Emails": {
                      "Mailkit": {
                        "marketing": {
                          "Server": "smtp.marketing.local",
                          "Port": 2525,
                          "SocketOptions": "SslOnConnect"
                        }
                      }
                    }
                  }
                }
                """
            )
            .Should()
            .BeEmpty();

        // (c) Unknown scalar key directly under default section must fail
        schema
            .Validate(
                """
                {
                  "Headless": {
                    "Emails": {
                      "Mailkit": {
                        "Portt": 587
                      }
                    }
                  }
                }
                """
            )
            .Should()
            .NotBeEmpty();

        // (d) Unknown key inside named sub-section must fail
        schema
            .Validate(
                """
                {
                  "Headless": {
                    "Emails": {
                      "Mailkit": {
                        "marketing": {
                          "Portt": 587
                        }
                      }
                    }
                  }
                }
                """
            )
            .Should()
            .NotBeEmpty();

        // (e) Invalid SocketOptions enum value must fail
        schema
            .Validate(
                """
                {
                  "Headless": {
                    "Emails": {
                      "Mailkit": {
                        "SocketOptions": "NotAValidMode"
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
    public async Task should_pack_schema_and_build_transitive_targets_and_emit_consumer_merged_schema()
    {
        var mailkitCsproj = Path.Combine(_repoRoot, "src", "Headless.Emails.Mailkit", "Headless.Emails.Mailkit.csproj");
        var packOut = Path.Combine(_tempDir, "pack");

        var packResult = await _RunDotNetAsync(
            ["pack", mailkitCsproj, "-c", "Release", "--no-build", "-nologo", "-o", packOut],
            _repoRoot,
            TestContext.Current.CancellationToken
        );
        packResult.ExitCode.Should().Be(0, packResult.CombinedOutput);

        var nupkgPath = Directory.GetFiles(packOut, "Headless.Emails.Mailkit.*.nupkg").Single();
        var extractDir = Path.Combine(_tempDir, "extracted");

        using (var archive = ZipFile.OpenRead(nupkgPath))
        {
            archive.GetEntry("ConfigurationSchema.json").Should().NotBeNull();
            var targetsEntry = archive.GetEntry("buildTransitive/Headless.Emails.Mailkit.targets");
            targetsEntry.Should().NotBeNull();

            using (var targetsReader = new StreamReader(targetsEntry!.Open()))
            {
                var targetsContent = await targetsReader.ReadToEndAsync(TestContext.Current.CancellationToken);
                targetsContent.Should().Contain("JsonSchemaSegment");
                targetsContent.Should().Contain(@"appsettings\..*json");
            }

            var nuspecEntry = archive.GetEntry("Headless.Emails.Mailkit.nuspec");
            nuspecEntry.Should().NotBeNull();
            using (var nuspecReader = new StreamReader(nuspecEntry!.Open()))
            {
                var nuspecContent = await nuspecReader.ReadToEndAsync(TestContext.Current.CancellationToken);
                nuspecContent.Should().NotContain("Headless.ConfigurationSchema.Generator");
            }

            archive.ExtractToDirectory(extractDir);
        }

        // Build a consumer project importing the extracted buildTransitive targets verbatim.
        var consumerDir = Path.Combine(_tempDir, "Consumer");
        Directory.CreateDirectory(consumerDir);
        var consumerCsproj = Path.Combine(consumerDir, "Consumer.csproj");
        var extractedTargets = Path.Combine(extractDir, "buildTransitive", "Headless.Emails.Mailkit.targets");

        await File.WriteAllTextAsync(
            consumerCsproj,
            $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <Nullable>enable</Nullable>
              </PropertyGroup>
              <Import Project="{extractedTargets}" />
            </Project>
            """,
            TestContext.Current.CancellationToken
        );
        await File.WriteAllTextAsync(
            Path.Combine(consumerDir, "App.cs"),
            "namespace Consumer; public sealed class App;",
            TestContext.Current.CancellationToken
        );

        var consumerBuild = await _RunDotNetAsync(
            ["build", consumerCsproj, "-c", "Release", "-nologo"],
            consumerDir,
            TestContext.Current.CancellationToken
        );
        consumerBuild.ExitCode.Should().Be(0, consumerBuild.CombinedOutput);

        var mergedSchemaPath = Path.Combine(consumerDir, "obj", "headless.appsettings.schema.json");
        File.Exists(mergedSchemaPath).Should().BeTrue();

        var mergedJson = await File.ReadAllTextAsync(mergedSchemaPath, TestContext.Current.CancellationToken);
        var schema = await JsonSchema.FromJsonAsync(mergedJson, TestContext.Current.CancellationToken);

        schema
            .Validate("""{ "Headless": { "Emails": { "Mailkit": { "Server": "smtp.example.com", "Port": 587 } } } }""")
            .Should()
            .BeEmpty();
        schema.Validate("""{ "Headless": { "Emails": { "Mailkit": { "Portt": 587 } } } }""").Should().NotBeEmpty();
    }

    private static async Task<ProcessResult> _RunDotNetAsync(
        IReadOnlyList<string> args,
        string workingDirectory,
        CancellationToken cancellationToken
    )
    {
        var startInfo = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };

        foreach (var arg in args)
        {
            startInfo.ArgumentList.Add(arg);
        }

        startInfo.Environment.Remove("MSBUILDDEBUGENGINE");

        using var process = Process.Start(startInfo)!;
        var stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);

        await process.WaitForExitAsync(cancellationToken);
        return new ProcessResult(process.ExitCode, await stdoutTask + Environment.NewLine + await stderrTask);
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

    private readonly record struct ProcessResult(int ExitCode, string CombinedOutput);
}
