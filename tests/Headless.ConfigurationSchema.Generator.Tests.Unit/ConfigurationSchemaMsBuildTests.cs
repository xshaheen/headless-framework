// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics;
using System.IO.Compression;
using System.Text.Json;
using NJsonSchema;

namespace Tests;

public sealed class ConfigurationSchemaMsBuildTests : IDisposable
{
    private readonly string _repoRoot = _FindRepoRoot();
    private readonly string _tempDir = Path.Combine(
        Path.GetTempPath(),
        $"headless-config-schema-msbuild-{Guid.NewGuid():N}"
    );

    public ConfigurationSchemaMsBuildTests()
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
    public async Task should_generate_detect_drift_on_incremental_build_and_update_with_property()
    {
        var projectDir = Path.Combine(_tempDir, "SamplePkg");
        Directory.CreateDirectory(projectDir);

        var targetsPath = Path.Combine(_repoRoot, "eng", "ConfigurationSchema.targets");
        var generatorProjectPath = Path.Combine(
            _repoRoot,
            "src",
            "Headless.ConfigurationSchema.Generator",
            "Headless.ConfigurationSchema.Generator.csproj"
        );

        var csprojPath = Path.Combine(projectDir, "SamplePkg.csproj");
        await File.WriteAllTextAsync(
            csprojPath,
            $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net11.0</TargetFramework>
                <Nullable>enable</Nullable>
                <ImplicitUsings>enable</ImplicitUsings>
                <GenerateDocumentationFile>true</GenerateDocumentationFile>
                <IsPackable>true</IsPackable>
                <PackageId>SamplePkg</PackageId>
                <Version>1.0.0</Version>
                <IncludeInternalConfigurationSchemaAttribute>true</IncludeInternalConfigurationSchemaAttribute>
                <ConfigurationSchemaGeneratorProjectPath>{generatorProjectPath}</ConfigurationSchemaGeneratorProjectPath>
              </PropertyGroup>
              <Import Project="{targetsPath}" />
            </Project>
            """,
            TestContext.Current.CancellationToken
        );

        var optionsPath = Path.Combine(projectDir, "SampleOptions.cs");
        await File.WriteAllTextAsync(
            optionsPath,
            """
            using Headless.ConfigurationSchema;

            namespace SamplePkg;

            /// <summary>Sample package options.</summary>
            [ConfigurationSchema("Headless:SamplePkg", AllowNamedSections = true)]
            public sealed class SampleOptions
            {
                /// <summary>Gets or sets the endpoint URL.</summary>
                public string Endpoint { get; set; } = "https://example.test";

                /// <summary>Gets or sets the retry count.</summary>
                public int Retries { get; set; } = 3;
            }
            """,
            TestContext.Current.CancellationToken
        );

        // First build creates ConfigurationSchema.json when absent.
        var firstBuild = await _RunDotNetAsync(
            ["build", csprojPath, "-c", "Release", "-nologo"],
            projectDir,
            TestContext.Current.CancellationToken
        );
        firstBuild.ExitCode.Should().Be(0, firstBuild.CombinedOutput);

        var committedSchemaPath = Path.Combine(projectDir, "ConfigurationSchema.json");
        File.Exists(committedSchemaPath).Should().BeTrue();
        var initialSchema = await File.ReadAllTextAsync(committedSchemaPath, TestContext.Current.CancellationToken);
        initialSchema.Should().Contain("\"Endpoint\"").And.Contain("\"Retries\"").And.Contain("https://example.test");

        // Second unmodified build succeeds cleanly.
        var cleanBuild = await _RunDotNetAsync(
            ["build", csprojPath, "-c", "Release", "-nologo", "--no-restore"],
            projectDir,
            TestContext.Current.CancellationToken
        );
        cleanBuild.ExitCode.Should().Be(0, cleanBuild.CombinedOutput);

        // Mutate options without regenerating -> build must fail naming UpdateConfigurationSchema=true.
        await File.WriteAllTextAsync(
            optionsPath,
            """
            using Headless.ConfigurationSchema;

            [assembly: ConfigurationSchema("Headless:SamplePkg", typeof(SamplePkg.SampleOptions), AllowNamedSections = true)]

            namespace SamplePkg;

            /// <summary>Sample package options.</summary>
            public sealed class SampleOptions
            {
                /// <summary>Gets or sets the endpoint URL.</summary>
                public string Endpoint { get; set; } = "https://example.test";

                /// <summary>Gets or sets the retry count.</summary>
                public int Retries { get; set; } = 5;

                /// <summary>Gets or sets whether tracing is enabled.</summary>
                public bool EnableTracing { get; set; } = true;
            }
            """,
            TestContext.Current.CancellationToken
        );

        var driftedBuild = await _RunDotNetAsync(
            ["build", csprojPath, "-c", "Release", "-nologo", "--no-restore"],
            projectDir,
            TestContext.Current.CancellationToken
        );
        driftedBuild.ExitCode.Should().NotBe(0, driftedBuild.CombinedOutput);
        driftedBuild.CombinedOutput.Should().Contain("ConfigurationSchema.json is out of date");
        driftedBuild.CombinedOutput.Should().Contain("UpdateConfigurationSchema=true");

        // Immediate incremental rebuild without fixing drift must STILL fail.
        var repeatedDriftedBuild = await _RunDotNetAsync(
            ["build", csprojPath, "-c", "Release", "-nologo", "--no-restore"],
            projectDir,
            TestContext.Current.CancellationToken
        );
        repeatedDriftedBuild.ExitCode.Should().NotBe(0);
        repeatedDriftedBuild.CombinedOutput.Should().Contain("ConfigurationSchema.json is out of date");

        // Incremental build with /p:UpdateConfigurationSchema=true updates the committed file.
        var updateBuild = await _RunDotNetAsync(
            ["build", csprojPath, "-c", "Release", "-nologo", "--no-restore", "/p:UpdateConfigurationSchema=true"],
            projectDir,
            TestContext.Current.CancellationToken
        );
        updateBuild.ExitCode.Should().Be(0, updateBuild.CombinedOutput);

        var updatedSchema = await File.ReadAllTextAsync(committedSchemaPath, TestContext.Current.CancellationToken);
        updatedSchema.Should().Contain("\"EnableTracing\"").And.Contain("\"default\": 5");

        // Follow-up normal build succeeds again.
        var postUpdateBuild = await _RunDotNetAsync(
            ["build", csprojPath, "-c", "Release", "-nologo", "--no-restore"],
            projectDir,
            TestContext.Current.CancellationToken
        );
        postUpdateBuild.ExitCode.Should().Be(0, postUpdateBuild.CombinedOutput);

        // Pack and verify .nupkg layout and absence of generator dependency.
        var packOut = Path.Combine(_tempDir, "nupkg");
        var packResult = await _RunDotNetAsync(
            ["pack", csprojPath, "-c", "Release", "-nologo", "--no-build", "-o", packOut],
            projectDir,
            TestContext.Current.CancellationToken
        );
        packResult.ExitCode.Should().Be(0, packResult.CombinedOutput);

        var nupkgPath = Path.Combine(packOut, "SamplePkg.1.0.0.nupkg");
        File.Exists(nupkgPath).Should().BeTrue();

        using var archive = ZipFile.OpenRead(nupkgPath);
        archive.GetEntry("ConfigurationSchema.json").Should().NotBeNull();
        archive.GetEntry("buildTransitive/SamplePkg.targets").Should().NotBeNull();

        var nuspecEntry = archive.GetEntry("SamplePkg.nuspec");
        nuspecEntry.Should().NotBeNull();
        using var nuspecReader = new StreamReader(nuspecEntry!.Open());
        var nuspecText = await nuspecReader.ReadToEndAsync(TestContext.Current.CancellationToken);
        nuspecText.Should().NotContain("Headless.ConfigurationSchema.Generator");
    }

    [Fact]
    public async Task should_skip_generator_on_unchanged_build_when_last_compile_left_schema_unchanged()
    {
        const string skippedMessage = "Skipping target \"CoreGenerateConfigurationSchema\"";

        var projectDir = Path.Combine(_tempDir, "UnchangedSchemaPkg");
        Directory.CreateDirectory(projectDir);

        var targetsPath = Path.Combine(_repoRoot, "eng", "ConfigurationSchema.targets");
        var generatorProjectPath = Path.Combine(
            _repoRoot,
            "src",
            "Headless.ConfigurationSchema.Generator",
            "Headless.ConfigurationSchema.Generator.csproj"
        );

        var csprojPath = Path.Combine(projectDir, "UnchangedSchemaPkg.csproj");
        await File.WriteAllTextAsync(
            csprojPath,
            $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net11.0</TargetFramework>
                <Nullable>enable</Nullable>
                <GenerateDocumentationFile>true</GenerateDocumentationFile>
                <IncludeInternalConfigurationSchemaAttribute>true</IncludeInternalConfigurationSchemaAttribute>
                <ConfigurationSchemaGeneratorProjectPath>{generatorProjectPath}</ConfigurationSchemaGeneratorProjectPath>
              </PropertyGroup>
              <Import Project="{targetsPath}" />
            </Project>
            """,
            TestContext.Current.CancellationToken
        );

        var optionsPath = Path.Combine(projectDir, "SampleOptions.cs");
        const string options = """
            using Headless.ConfigurationSchema;

            namespace UnchangedSchemaPkg;

            /// <summary>Sample options.</summary>
            [ConfigurationSchema("Headless:UnchangedSchema")]
            public sealed class SampleOptions
            {
                /// <summary>Gets or sets the key.</summary>
                public string Key { get; set; } = "initial";
            }
            """;
        await File.WriteAllTextAsync(optionsPath, options, TestContext.Current.CancellationToken);

        var firstBuild = await _RunDotNetAsync(
            ["build", csprojPath, "-c", "Release", "-nologo"],
            projectDir,
            TestContext.Current.CancellationToken
        );
        firstBuild.ExitCode.Should().Be(0, firstBuild.CombinedOutput);

        // Recompile the assembly without changing any option, so the generated schema stays the same.
        await File.WriteAllTextAsync(
            optionsPath,
            options + "\n\ninternal static class Unrelated;\n",
            TestContext.Current.CancellationToken
        );

        var recompiledBuild = await _RunDotNetAsync(
            ["build", csprojPath, "-c", "Release", "-nologo", "--no-restore", "-v:detailed"],
            projectDir,
            TestContext.Current.CancellationToken
        );
        recompiledBuild.ExitCode.Should().Be(0, recompiledBuild.CombinedOutput);
        recompiledBuild.CombinedOutput.Should().NotContain(skippedMessage, "the recompiled assembly is a newer input");

        var unchangedBuild = await _RunDotNetAsync(
            ["build", csprojPath, "-c", "Release", "-nologo", "--no-restore", "-v:detailed"],
            projectDir,
            TestContext.Current.CancellationToken
        );
        unchangedBuild.ExitCode.Should().Be(0, unchangedBuild.CombinedOutput);
        unchangedBuild.CombinedOutput.Should().Contain(skippedMessage);
    }

    [Fact]
    public async Task should_merge_multiple_json_schema_segments_in_consumer_build_and_honor_opt_out()
    {
        var packageTargetsTemplate = Path.Combine(_repoRoot, "eng", "ConfigurationSchema.Package.targets");

        // Simulate two extracted NuGet packages sharing the Headless root.
        var pkg1Root = Path.Combine(_tempDir, "pkg1");
        var pkg2Root = Path.Combine(_tempDir, "pkg2");
        Directory.CreateDirectory(Path.Combine(pkg1Root, "buildTransitive"));
        Directory.CreateDirectory(Path.Combine(pkg2Root, "buildTransitive"));

        var pkg1Targets = Path.Combine(pkg1Root, "buildTransitive", "Headless.Pkg1.targets");
        var pkg2Targets = Path.Combine(pkg2Root, "buildTransitive", "Headless.Pkg2.targets");
        File.Copy(packageTargetsTemplate, pkg1Targets);
        File.Copy(packageTargetsTemplate, pkg2Targets);

        await File.WriteAllTextAsync(
            Path.Combine(pkg1Root, "ConfigurationSchema.json"),
            """
            {
              "$schema": "http://json-schema.org/draft-07/schema#",
              "definitions": {
                "Headless.Pkg1.Pkg1Options": {
                  "type": "object",
                  "additionalProperties": false,
                  "properties": {
                    "Host": { "type": "string" }
                  }
                }
              },
              "type": "object",
              "properties": {
                "Headless": {
                  "type": "object",
                  "properties": {
                    "Pkg1": {
                      "type": "object",
                      "properties": {
                        "Host": { "type": "string" }
                      },
                      "additionalProperties": { "$ref": "#/definitions/Headless.Pkg1.Pkg1Options" }
                    }
                  }
                }
              }
            }
            """,
            TestContext.Current.CancellationToken
        );

        await File.WriteAllTextAsync(
            Path.Combine(pkg2Root, "ConfigurationSchema.json"),
            """
            {
              "$schema": "http://json-schema.org/draft-07/schema#",
              "type": "object",
              "properties": {
                "Headless": {
                  "type": "object",
                  "properties": {
                    "Pkg2": {
                      "type": "object",
                      "additionalProperties": false,
                      "properties": {
                        "Port": { "type": "integer", "default": 6379 }
                      }
                    }
                  }
                }
              }
            }
            """,
            TestContext.Current.CancellationToken
        );

        var consumerDir = Path.Combine(_tempDir, "ConsumerApp");
        Directory.CreateDirectory(consumerDir);
        var consumerCsproj = Path.Combine(consumerDir, "ConsumerApp.csproj");

        await File.WriteAllTextAsync(
            consumerCsproj,
            $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net11.0</TargetFramework>
                <Nullable>enable</Nullable>
              </PropertyGroup>
              <Import Project="{pkg1Targets}" />
              <Import Project="{pkg2Targets}" />
            </Project>
            """,
            TestContext.Current.CancellationToken
        );
        await File.WriteAllTextAsync(
            Path.Combine(consumerDir, "Class1.cs"),
            "namespace ConsumerApp; public sealed class Class1;",
            TestContext.Current.CancellationToken
        );

        var buildResult = await _RunDotNetAsync(
            ["build", consumerCsproj, "-c", "Release", "-nologo"],
            consumerDir,
            TestContext.Current.CancellationToken
        );
        buildResult.ExitCode.Should().Be(0, buildResult.CombinedOutput);

        var mergedSchemaPath = Path.Combine(consumerDir, "obj", "headless.appsettings.schema.json");
        File.Exists(mergedSchemaPath).Should().BeTrue();

        var mergedJson = await File.ReadAllTextAsync(mergedSchemaPath, TestContext.Current.CancellationToken);
        using (var doc = JsonDocument.Parse(mergedJson))
        {
            var headless = doc.RootElement.GetProperty("properties").GetProperty("Headless").GetProperty("properties");
            headless.TryGetProperty("Pkg1", out _).Should().BeTrue();
            headless.TryGetProperty("Pkg2", out _).Should().BeTrue();
        }

        var schema = await JsonSchema.FromJsonAsync(mergedJson, TestContext.Current.CancellationToken);
        schema
            .Validate(
                """
                {
                  "Headless": {
                    "Pkg1": { "Host": "smtp.local", "secondary": { "Host": "smtp2.local" } },
                    "Pkg2": { "Port": 6380 }
                  }
                }
                """
            )
            .Should()
            .BeEmpty();
        schema.Validate("""{ "Headless": { "Pkg2": { "Portt": 6380 } } }""").Should().NotBeEmpty();

        // Incremental rebuild must not rewrite the file when nothing changed.
        var sentinelTime = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(mergedSchemaPath, sentinelTime);

        var secondBuild = await _RunDotNetAsync(
            ["build", consumerCsproj, "-c", "Release", "-nologo", "--no-restore"],
            consumerDir,
            TestContext.Current.CancellationToken
        );
        secondBuild.ExitCode.Should().Be(0, secondBuild.CombinedOutput);
        File.GetLastWriteTimeUtc(mergedSchemaPath).Should().Be(sentinelTime);

        // Opt-out via /p:HeadlessMergeConfigurationSchema=false skips creating the file.
        File.Delete(mergedSchemaPath);
        var optOutBuild = await _RunDotNetAsync(
            [
                "build",
                consumerCsproj,
                "-c",
                "Release",
                "-nologo",
                "--no-restore",
                "/p:HeadlessMergeConfigurationSchema=false",
            ],
            consumerDir,
            TestContext.Current.CancellationToken
        );
        optOutBuild.ExitCode.Should().Be(0, optOutBuild.CombinedOutput);
        File.Exists(mergedSchemaPath).Should().BeFalse();

        // Overriding HeadlessMergedConfigurationSchemaPath places no lock file beside the custom output path.
        var customOutputDir = Path.Combine(consumerDir, "schemas");
        var customOutputPath = Path.Combine(customOutputDir, "custom.schema.json");
        var overrideBuild = await _RunDotNetAsync(
            [
                "build",
                consumerCsproj,
                "-c",
                "Release",
                "-nologo",
                "--no-restore",
                $"/p:HeadlessMergedConfigurationSchemaPath={customOutputPath}",
            ],
            consumerDir,
            TestContext.Current.CancellationToken
        );
        overrideBuild.ExitCode.Should().Be(0, overrideBuild.CombinedOutput);
        File.Exists(customOutputPath).Should().BeTrue();
        Directory.GetFiles(customOutputDir, "*.lock").Should().BeEmpty();
    }

    [Fact]
    public async Task should_fail_when_last_schema_declaration_is_removed_and_delete_stale_schema_on_update()
    {
        var projectDir = Path.Combine(_tempDir, "RemovedDeclPkg");
        Directory.CreateDirectory(projectDir);

        var targetsPath = Path.Combine(_repoRoot, "eng", "ConfigurationSchema.targets");
        var generatorProjectPath = Path.Combine(
            _repoRoot,
            "src",
            "Headless.ConfigurationSchema.Generator",
            "Headless.ConfigurationSchema.Generator.csproj"
        );

        var csprojPath = Path.Combine(projectDir, "RemovedDeclPkg.csproj");
        await File.WriteAllTextAsync(
            csprojPath,
            $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net11.0</TargetFramework>
                <Nullable>enable</Nullable>
                <ImplicitUsings>enable</ImplicitUsings>
                <GenerateDocumentationFile>true</GenerateDocumentationFile>
                <IncludeInternalConfigurationSchemaAttribute>true</IncludeInternalConfigurationSchemaAttribute>
                <ConfigurationSchemaGeneratorProjectPath>{generatorProjectPath}</ConfigurationSchemaGeneratorProjectPath>
              </PropertyGroup>
              <Import Project="{targetsPath}" />
            </Project>
            """,
            TestContext.Current.CancellationToken
        );

        var optionsPath = Path.Combine(projectDir, "RemovedOptions.cs");
        await File.WriteAllTextAsync(
            optionsPath,
            """
            using Headless.ConfigurationSchema;

            namespace RemovedDeclPkg;

            /// <summary>Options to be removed.</summary>
            [ConfigurationSchema("Headless:Removed")]
            public sealed class RemovedOptions
            {
                /// <summary>Gets or sets the key.</summary>
                public string Key { get; set; } = "initial";
            }
            """,
            TestContext.Current.CancellationToken
        );

        var firstBuild = await _RunDotNetAsync(
            ["build", csprojPath, "-c", "Release", "-nologo"],
            projectDir,
            TestContext.Current.CancellationToken
        );
        firstBuild.ExitCode.Should().Be(0, firstBuild.CombinedOutput);

        var committedSchemaPath = Path.Combine(projectDir, "ConfigurationSchema.json");
        File.Exists(committedSchemaPath).Should().BeTrue();

        // Remove the last [assembly: ConfigurationSchema] declaration while leaving ConfigurationSchema.json behind.
        await File.WriteAllTextAsync(
            optionsPath,
            """
            namespace RemovedDeclPkg;

            /// <summary>Options no longer declaring a schema.</summary>
            public sealed class RemovedOptions
            {
                /// <summary>Gets or sets the key.</summary>
                public string Key { get; set; } = "initial";
            }
            """,
            TestContext.Current.CancellationToken
        );

        var staleBuild = await _RunDotNetAsync(
            ["build", csprojPath, "-c", "Release", "-nologo", "--no-restore"],
            projectDir,
            TestContext.Current.CancellationToken
        );
        staleBuild.ExitCode.Should().NotBe(0, staleBuild.CombinedOutput);
        staleBuild.CombinedOutput.Should().Contain("ConfigurationSchema.json");
        staleBuild.CombinedOutput.Should().Contain("UpdateConfigurationSchema=true");

        var updateBuild = await _RunDotNetAsync(
            ["build", csprojPath, "-c", "Release", "-nologo", "--no-restore", "/p:UpdateConfigurationSchema=true"],
            projectDir,
            TestContext.Current.CancellationToken
        );
        updateBuild.ExitCode.Should().Be(0, updateBuild.CombinedOutput);
        File.Exists(committedSchemaPath).Should().BeFalse();

        var cleanBuild = await _RunDotNetAsync(
            ["build", csprojPath, "-c", "Release", "-nologo", "--no-restore"],
            projectDir,
            TestContext.Current.CancellationToken
        );
        cleanBuild.ExitCode.Should().Be(0, cleanBuild.CombinedOutput);
    }

    [Fact]
    public async Task should_merge_target_conditional_schema_segments_across_multi_target_builds()
    {
        var packageTargetsTemplate = Path.Combine(_repoRoot, "eng", "ConfigurationSchema.Package.targets");

        var pkg1Root = Path.Combine(_tempDir, "mt-pkg1");
        var pkg2Root = Path.Combine(_tempDir, "mt-pkg2");
        Directory.CreateDirectory(Path.Combine(pkg1Root, "buildTransitive"));
        Directory.CreateDirectory(Path.Combine(pkg2Root, "buildTransitive"));

        var pkg1Targets = Path.Combine(pkg1Root, "buildTransitive", "Headless.Net10Pkg.targets");
        var pkg2Targets = Path.Combine(pkg2Root, "buildTransitive", "Headless.Net11Pkg.targets");
        File.Copy(packageTargetsTemplate, pkg1Targets);
        File.Copy(packageTargetsTemplate, pkg2Targets);

        await File.WriteAllTextAsync(
            Path.Combine(pkg1Root, "ConfigurationSchema.json"),
            """
            {
              "$schema": "http://json-schema.org/draft-07/schema#",
              "type": "object",
              "properties": {
                "Headless": {
                  "type": "object",
                  "properties": {
                    "Net10Only": {
                      "type": "object",
                      "additionalProperties": false,
                      "properties": {
                        "Endpoint": { "type": "string" }
                      }
                    }
                  }
                }
              }
            }
            """,
            TestContext.Current.CancellationToken
        );

        await File.WriteAllTextAsync(
            Path.Combine(pkg2Root, "ConfigurationSchema.json"),
            """
            {
              "$schema": "http://json-schema.org/draft-07/schema#",
              "type": "object",
              "properties": {
                "Headless": {
                  "type": "object",
                  "properties": {
                    "Net11Only": {
                      "type": "object",
                      "additionalProperties": false,
                      "properties": {
                        "Port": { "type": "integer", "default": 587 }
                      }
                    }
                  }
                }
              }
            }
            """,
            TestContext.Current.CancellationToken
        );

        var consumerDir = Path.Combine(_tempDir, "MultiTargetConsumer");
        Directory.CreateDirectory(consumerDir);
        var consumerCsproj = Path.Combine(consumerDir, "MultiTargetConsumer.csproj");

        await File.WriteAllTextAsync(
            consumerCsproj,
            $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFrameworks>net10.0;net11.0</TargetFrameworks>
                <Nullable>enable</Nullable>
              </PropertyGroup>
              <Import Project="{pkg1Targets}" Condition="'$(TargetFramework)' == 'net10.0'" />
              <Import Project="{pkg2Targets}" Condition="'$(TargetFramework)' == 'net11.0'" />
            </Project>
            """,
            TestContext.Current.CancellationToken
        );
        await File.WriteAllTextAsync(
            Path.Combine(consumerDir, "App.cs"),
            "namespace MultiTargetConsumer; public sealed class App;",
            TestContext.Current.CancellationToken
        );

        var buildResult = await _RunDotNetAsync(
            ["build", consumerCsproj, "-c", "Release", "-nologo", "-m"],
            consumerDir,
            TestContext.Current.CancellationToken
        );
        buildResult.ExitCode.Should().Be(0, buildResult.CombinedOutput);

        var mergedSchemaPath = Path.Combine(consumerDir, "obj", "headless.appsettings.schema.json");
        File.Exists(mergedSchemaPath).Should().BeTrue();

        var mergedJson = await File.ReadAllTextAsync(mergedSchemaPath, TestContext.Current.CancellationToken);
        using (var doc = JsonDocument.Parse(mergedJson))
        {
            var headless = doc.RootElement.GetProperty("properties").GetProperty("Headless").GetProperty("properties");
            headless.TryGetProperty("Net10Only", out _).Should().BeTrue("net10.0 conditional segment must survive");
            headless.TryGetProperty("Net11Only", out _).Should().BeTrue("net11.0 conditional segment must survive");
        }

        var schema = await JsonSchema.FromJsonAsync(mergedJson, TestContext.Current.CancellationToken);
        schema
            .Validate(
                """
                {
                  "Headless": {
                    "Net10Only": { "Endpoint": "https://a.test" },
                    "Net11Only": { "Port": 2525 }
                  }
                }
                """
            )
            .Should()
            .BeEmpty();

        // Dropping the net10.0 conditional schema import without cleaning obj/ must evict Net10Only from the merged schema.
        await File.WriteAllTextAsync(
            consumerCsproj,
            $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFrameworks>net10.0;net11.0</TargetFrameworks>
                <Nullable>enable</Nullable>
              </PropertyGroup>
              <Import Project="{pkg2Targets}" Condition="'$(TargetFramework)' == 'net11.0'" />
            </Project>
            """,
            TestContext.Current.CancellationToken
        );

        var rebuildAfterDrop = await _RunDotNetAsync(
            ["build", consumerCsproj, "-c", "Release", "-nologo", "-m"],
            consumerDir,
            TestContext.Current.CancellationToken
        );
        rebuildAfterDrop.ExitCode.Should().Be(0, rebuildAfterDrop.CombinedOutput);

        var updatedJson = await File.ReadAllTextAsync(mergedSchemaPath, TestContext.Current.CancellationToken);
        using (var updatedDoc = JsonDocument.Parse(updatedJson))
        {
            var headless = updatedDoc
                .RootElement.GetProperty("properties")
                .GetProperty("Headless")
                .GetProperty("properties");
            headless.TryGetProperty("Net10Only", out _).Should().BeFalse("removed net10.0 segment must be pruned");
            headless.TryGetProperty("Net11Only", out _).Should().BeTrue("remaining net11.0 segment must stay");
        }
    }

    [Fact]
    public async Task should_not_pack_configuration_schema_when_generator_is_disabled()
    {
        var projectDir = Path.Combine(_tempDir, "DisabledGenPkg");
        Directory.CreateDirectory(projectDir);

        var targetsPath = Path.Combine(_repoRoot, "eng", "ConfigurationSchema.targets");
        var generatorProjectPath = Path.Combine(
            _repoRoot,
            "src",
            "Headless.ConfigurationSchema.Generator",
            "Headless.ConfigurationSchema.Generator.csproj"
        );

        var csprojPath = Path.Combine(projectDir, "DisabledGenPkg.csproj");
        await File.WriteAllTextAsync(
            csprojPath,
            $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net11.0</TargetFramework>
                <Nullable>enable</Nullable>
                <ImplicitUsings>enable</ImplicitUsings>
                <ConfigurationSchemaGeneratorProjectPath>{generatorProjectPath}</ConfigurationSchemaGeneratorProjectPath>
              </PropertyGroup>
              <Import Project="{targetsPath}" />
            </Project>
            """,
            TestContext.Current.CancellationToken
        );
        await File.WriteAllTextAsync(
            Path.Combine(projectDir, "ConfigurationSchema.json"),
            """{ "$schema": "http://json-schema.org/draft-07/schema#", "type": "object", "properties": {} }""",
            TestContext.Current.CancellationToken
        );
        await File.WriteAllTextAsync(
            Path.Combine(projectDir, "Dummy.cs"),
            "namespace DisabledGenPkg; public sealed class Dummy;",
            TestContext.Current.CancellationToken
        );

        var packDir = Path.Combine(projectDir, "nupkg");
        var packResult = await _RunDotNetAsync(
            ["pack", csprojPath, "-c", "Release", "-nologo", "-o", packDir, "/p:EnableConfigurationSchema=false"],
            projectDir,
            TestContext.Current.CancellationToken
        );
        packResult.ExitCode.Should().Be(0, packResult.CombinedOutput);

        var nupkg = Directory.GetFiles(packDir, "*.nupkg").Should().ContainSingle().Subject;
        using var archive = System.IO.Compression.ZipFile.OpenRead(nupkg);
        archive.Entries.Select(e => e.FullName).Should().NotContain("ConfigurationSchema.json");
        archive
            .Entries.Select(e => e.FullName)
            .Should()
            .NotContain(name => name.StartsWith("buildTransitive/", StringComparison.OrdinalIgnoreCase));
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

        // Prevent outer test runner / build variables from interfering with temp MSBuild invocations.
        startInfo.Environment.Remove("MSBUILDDEBUGENGINE");

        using var process = Process.Start(startInfo)!;
        var stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);

        await process.WaitForExitAsync(cancellationToken);
        var stdout = await stdoutTask;
        var stderr = await stderrTask;

        return new ProcessResult(process.ExitCode, stdout + Environment.NewLine + stderr);
    }

    private readonly record struct ProcessResult(int ExitCode, string CombinedOutput);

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
