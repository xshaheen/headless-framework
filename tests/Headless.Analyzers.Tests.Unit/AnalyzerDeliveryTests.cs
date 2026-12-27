// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using System.Text.Json;
using Headless;
using Headless.Testing.Tests;

namespace Tests;

/// <summary>
/// Proves which projects get the analyzers, with the packages a consumer restores and with the project references this
/// repository builds with. The two paths share no MSBuild code, so neither proves the other.
/// </summary>
public sealed class AnalyzerDeliveryTests(AnalyzerDeliveryTests.PackageFeed feed)
    : TestBase,
        IClassFixture<AnalyzerDeliveryTests.PackageFeed>
{
    private const string _AnalyzerFileName = "Headless.Analyzers.dll";
    private const string _CarrierProject = "src/Headless.Checks/Headless.Checks.csproj";
    private const string _EmailProject = "src/Headless.Emails.Abstractions/Headless.Emails.Abstractions.csproj";
    private const string _PrimitivesProject = "src/Headless.Primitives/Headless.Primitives.csproj";
    private const string _PrimitivesAbstractionsProject =
        "src/Headless.Generator.Primitives.Abstractions/Headless.Generator.Primitives.Abstractions.csproj";
    private const string _SmsProject = "src/Headless.Sms.Abstractions/Headless.Sms.Abstractions.csproj";

    // The configuration this test was built in is the one whose build output exists to pack and resolve.
    private static readonly string _Configuration = typeof(AnalyzerDeliveryTests)
        .Assembly.GetCustomAttribute<AssemblyConfigurationAttribute>()!
        .Configuration;

    [Fact]
    public void should_pack_the_analyzer_outside_the_folder_nuget_loads_by_itself()
    {
        using var package = ZipFile.OpenRead(feed.PackagePath("Headless.Checks"));
        var entries = package.Entries.Select(entry => entry.FullName).ToList();

        entries.Should().Contain("buildTransitive/Headless.Checks.targets");
        entries
            .Where(name => name.EndsWith(_AnalyzerFileName, StringComparison.Ordinal))
            .Should()
            .Equal($"tools/roslyn/{_AnalyzerFileName}");
        entries.Should().NotContain(name => name.StartsWith("analyzers/", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("Relay")] // only through a library that references only the email abstractions
    [InlineData("Relay;Headless.Emails.Abstractions;Headless.Sms.Abstractions;Headless.Checks")] // by several paths
    [InlineData("Headless.Checks")] // directly
    public async Task should_give_a_package_consumer_the_analyzer_once(string packages)
    {
        var project = await feed.WriteProjectAsync("Consumer", packages.Split(';'), "", AbortToken);

        var restore = await _RunDotNetAsync(["restore", project], AbortToken);
        restore.ExitCode.Should().Be(0, restore.Output.ToString());

        (await _GetAnalyzersAsync(project, "ResolveLockFileAnalyzers", AbortToken)).Should().Equal(_AnalyzerFileName);
    }

    [Fact]
    public async Task should_fail_the_build_of_an_indirect_consumer_that_ignores_a_send()
    {
        const string source = """
            public static class Caller
            {
                public static async System.Threading.Tasks.Task RunAsync(
                    Headless.Emails.IEmailSender sender,
                    Headless.Emails.SendSingleEmailRequest request
                )
                {
                    await sender.SendAsync(request);
                }
            }
            """;
        var project = await feed.WriteProjectAsync("Consumer", ["Relay"], source, AbortToken);

        var build = await _RunDotNetAsync(["build", project, "-nologo"], AbortToken);

        build.ExitCode.Should().NotBe(0);
        build.Output.ToString().Should().Contain("error HF3001").And.Contain("check Success or FailureError");
    }

    [Fact]
    public async Task should_preserve_must_use_attribute_across_a_packed_library_and_fail_a_consumer_build()
    {
        const string librarySource = """
            using Headless.Checks;

            namespace PackedLib;

            [MustUse("inspect Status before continuing")]
            public readonly record struct PackedOutcome(bool Ok);

            public static class PackedApi
            {
                public static PackedOutcome Evaluate() => new(true);

                [MustUse("use the computed token")]
                public static string ComputeToken() => "tok";
            }
            """;

        var libraryProject = await feed.WriteProjectAsync("PackedLib", ["Headless.Checks"], librarySource, AbortToken);
        await feed.PackProjectAsync(libraryProject, AbortToken);

        const string consumerSource = """
            public static class ConsumerCaller
            {
                public static void IgnoreType()
                {
                    PackedLib.PackedApi.Evaluate();
                }

                public static void IgnoreMethod()
                {
                    PackedLib.PackedApi.ComputeToken();
                }
            }
            """;

        var consumerProject = await feed.WriteProjectAsync("PackedConsumer", ["PackedLib"], consumerSource, AbortToken);

        var build = await _RunDotNetAsync(["build", consumerProject, "-nologo"], AbortToken);

        build.ExitCode.Should().NotBe(0);
        build
            .Output.ToString()
            .Should()
            .Contain("error HF3001")
            .And.Contain("inspect Status before continuing")
            .And.Contain("use the computed token");
    }

    [Fact]
    public async Task should_fail_the_build_of_an_indirect_consumer_that_maps_a_raw_result_once()
    {
        const string source = """
            using Headless.Primitives;
            using Microsoft.AspNetCore.Builder;
            using Microsoft.AspNetCore.Routing;

            public static class Endpoints
            {
                public static void Map(IEndpointRouteBuilder app) => app.MapGet("/", () => Result.Success);
            }
            """;
        var project = await feed.WriteProjectAsync(
            "Consumer",
            ["ResultRelay"],
            source,
            AbortToken,
            """<FrameworkReference Include="Microsoft.AspNetCore.App" />"""
        );

        // 'dotnet build' prints every error again in a summary, which would hide a rule that ran twice.
        var build = await _RunDotNetAsync(["msbuild", project, "-restore", "-nologo", "-clp:NoSummary"], AbortToken);

        build.ExitCode.Should().NotBe(0);
        build
            .Output.Select(line => line.Text)
            .Where(text => text.Contains("error ", StringComparison.Ordinal))
            .Should()
            .ContainSingle(build.Output.ToString())
            .Which.Should()
            .Contain("error HE004");
    }

    [Theory]
    [InlineData(_EmailProject)]
    [InlineData("tests/Headless.Analyzers.Tests.Unit/Headless.Analyzers.Tests.Unit.csproj")]
    public async Task should_give_a_project_of_this_repository_the_analyzer_once(string project)
    {
        var analyzers = await _GetAnalyzersAsync(
            RepositoryFiles.FullPath(project),
            "_AddHeadlessAnalyzers",
            AbortToken,
            "-p:BuildProjectReferences=false"
        );

        analyzers.Should().Equal(_AnalyzerFileName);
    }

    [Fact]
    public async Task should_find_the_analyzer_when_the_carrier_is_packed_for_one_framework()
    {
        var result = await _RunDotNetAsync(
            [
                "msbuild",
                RepositoryFiles.FullPath(_CarrierProject),
                "-t:GetHeadlessAnalyzers",
                "-getTargetResult:GetHeadlessAnalyzers",
                $"-p:Configuration={_Configuration}",
                "-p:TargetFramework=net11.0",
            ],
            AbortToken
        );

        result.ExitCode.Should().Be(0, result.Output.ToString());
        result.Output.ToString().Should().Contain("netstandard2.0").And.NotContain("net11.0");
    }

    private static async Task<IReadOnlyList<string>> _GetAnalyzersAsync(
        string project,
        string target,
        CancellationToken cancellationToken,
        params string[] properties
    )
    {
        var result = await _RunDotNetAsync(
            [
                "msbuild",
                project,
                $"-t:{target}",
                "-getItem:Analyzer",
                $"-p:Configuration={_Configuration}",
                .. properties,
            ],
            cancellationToken
        );
        result.ExitCode.Should().Be(0, result.Output.ToString());

        var json = string.Join(
            '\n',
            result.Output.Where(line => line.Type is ProcessOutputType.StandardOutput).Select(line => line.Text)
        );
        using var document = JsonDocument.Parse(json);

        return
        [
            .. document
                .RootElement.GetProperty("Items")
                .GetProperty("Analyzer")
                .EnumerateArray()
                .Select(item => Path.GetFileName(item.GetProperty("FullPath").GetString()!))
                .Where(name => name.StartsWith("Headless.", StringComparison.Ordinal)),
        ];
    }

    private static Task<ProcessResult> _RunDotNetAsync(
        IEnumerable<string> arguments,
        CancellationToken cancellationToken
    )
    {
        var arg = arguments.ToList();

        // The project's folder decides which global.json and nuget.config apply.
        return ProcessHelper.RunAsTaskAsync("dotnet", arg, Path.GetDirectoryName(arg[1]), cancellationToken);
    }

    /// <summary>A folder outside the repository with the packages under test as its only package source.</summary>
    public sealed class PackageFeed : IAsyncLifetime
    {
        // Never published, so a restore that reached another source could not satisfy it.
        private const string _Version = "0.0.1-delivery";

        private readonly string _root = Path.Combine(Path.GetTempPath(), $"headless-analyzers-{Guid.NewGuid():N}");
        private int _projects;

        private string Feed => Path.Combine(_root, "feed");

        public string PackagePath(string package) => Path.Combine(Feed, $"{package}.{_Version}.nupkg");

        public async ValueTask InitializeAsync()
        {
            Directory.CreateDirectory(Feed);
            await File.WriteAllTextAsync(
                Path.Combine(_root, "nuget.config"),
                """
                <configuration>
                  <config><add key="globalPackagesFolder" value="packages" /></config>
                  <packageSources><clear /><add key="feed" value="feed" /></packageSources>
                </configuration>
                """
            );

            string[] projects =
            [
                _CarrierProject,
                _EmailProject,
                _PrimitivesAbstractionsProject,
                _PrimitivesProject,
                _SmsProject,
            ];

            foreach (var project in projects)
            {
                await _PackAsync(
                    RepositoryFiles.FullPath(project),
                    "--no-build",
                    $"-p:MinVerVersionOverride={_Version}",
                    "-p:GenerateSBOM=false"
                );
            }

            foreach (
                var (name, package) in new[]
                {
                    ("Relay", "Headless.Emails.Abstractions"),
                    ("ResultRelay", "Headless.Primitives"),
                }
            )
            {
                await _PackAsync(
                    await WriteProjectAsync(name, [package], "", CancellationToken.None),
                    $"-p:Version={_Version}"
                );
            }
        }

        public ValueTask DisposeAsync()
        {
            Directory.Delete(_root, recursive: true);

            return ValueTask.CompletedTask;
        }

        /// <summary>Writes a project of its own folder that references <paramref name="packages"/>.</summary>
        public async Task<string> WriteProjectAsync(
            string name,
            IEnumerable<string> packages,
            string source,
            CancellationToken cancellationToken,
            string items = ""
        )
        {
            var folder = Directory.CreateDirectory(Path.Combine(_root, $"{name}{++_projects}")).FullName;
            var project = Path.Combine(folder, $"{name}.csproj");
            var references = packages.Select(package =>
                $"""<PackageReference Include="{package}" Version="{_Version}" />"""
            );

            await File.WriteAllTextAsync(Path.Combine(folder, "Source.cs"), source, cancellationToken);
            await File.WriteAllTextAsync(
                project,
                $"""
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
                  <ItemGroup>{string.Concat(references)}{items}</ItemGroup>
                </Project>
                """,
                cancellationToken
            );

            return project;
        }

        public Task PackProjectAsync(string project, CancellationToken cancellationToken) =>
            _PackAsync(project, cancellationToken, $"-p:Version={_Version}");

        private async Task _PackAsync(string project, params string[] options) =>
            await _PackAsync(project, CancellationToken.None, options);

        private async Task _PackAsync(string project, CancellationToken cancellationToken, params string[] options)
        {
            var pack = await _RunDotNetAsync(
                ["pack", project, "-c", _Configuration, "-o", Feed, "-nologo", .. options],
                cancellationToken
            );
            pack.ExitCode.Should().Be(0, pack.Output.ToString());
        }
    }
}
