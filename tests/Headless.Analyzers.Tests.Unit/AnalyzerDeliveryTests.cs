// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using System.Text.Json;
using Headless;
using Headless.Testing.Tests;

namespace Tests;

/// <summary>
/// Proves which projects get the analyzers and the module generator, with the packages a consumer restores and with the project references this
/// repository builds with. The two paths share no MSBuild code, so neither proves the other.
/// </summary>
public sealed class AnalyzerDeliveryTests(AnalyzerDeliveryTests.PackageFeed feed)
    : TestBase,
        IClassFixture<AnalyzerDeliveryTests.PackageFeed>
{
    private const string _AnalyzerFileName = "Headless.Analyzers.dll";
    private const string _GeneratorFileName = "Headless.Modules.SourceGenerator.dll";
    private const string _CarrierProject = "src/Headless.Checks/Headless.Checks.csproj";
    private const string _EmailProject = "src/Headless.Emails.Abstractions/Headless.Emails.Abstractions.csproj";
    private const string _SmsProject = "src/Headless.Sms.Abstractions/Headless.Sms.Abstractions.csproj";

    // The configuration this test was built in is the one whose build output exists to pack and resolve.
    private static readonly string _Configuration = typeof(AnalyzerDeliveryTests)
        .Assembly.GetCustomAttribute<AssemblyConfigurationAttribute>()!
        .Configuration;

    [Fact]
    public void should_pack_the_analyzers_outside_the_folder_nuget_loads_by_itself()
    {
        using var package = ZipFile.OpenRead(feed.PackagePath("Headless.Checks"));
        var entries = package.Entries.Select(entry => entry.FullName).ToList();

        entries.Should().Contain("buildTransitive/Headless.Checks.targets");
        entries
            .Where(name => name.StartsWith("tools/", StringComparison.Ordinal))
            .Should()
            .BeEquivalentTo($"tools/roslyn/{_AnalyzerFileName}", $"tools/roslyn/{_GeneratorFileName}");
        entries.Should().NotContain(name => name.StartsWith("analyzers/", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("Relay")] // only through a library that references only the email abstractions
    [InlineData("Relay;Headless.Emails.Abstractions;Headless.Sms.Abstractions;Headless.Checks")] // by several paths
    [InlineData("Headless.Checks")] // directly
    public async Task should_give_a_package_consumer_each_analyzer_once(string packages)
    {
        var project = await feed.WriteProjectAsync("Consumer", packages.Split(';'), "", AbortToken);

        var restore = await _RunDotNetAsync(["restore", project], AbortToken);
        restore.ExitCode.Should().Be(0, restore.Output.ToString());

        (await _GetAnalyzersAsync(project, "ResolveLockFileAnalyzers", AbortToken))
            .Should()
            .BeEquivalentTo(_AnalyzerFileName, _GeneratorFileName);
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
        build.Output.ToString().Should().Contain("error HF3002");
    }

    [Theory]
    [InlineData("", null)] // a consumer gets its module with no setup
    [InlineData("<GenerateHeadlessAppModule>false</GenerateHeadlessAppModule>", "error CS0234")]
    public async Task should_generate_the_module_of_a_consumer_unless_it_opts_out(string properties, string? error)
    {
        // given a project that adds its own module, beside stand-ins for the endpoint package and ASP.NET Core
        const string source = """
            using Headless.Hosting;

            public sealed class Orders : Headless.Api.IEndpointGroup
            {
                public static void Map(Microsoft.AspNetCore.Routing.IEndpointRouteBuilder endpoints) { }
            }

            public static class Host
            {
                public static void Configure(Microsoft.Extensions.DependencyInjection.IServiceCollection services) =>
                    services.AddModule<Consumer.AppModule>();
            }

            namespace Consumer { public sealed class Marker; }

            namespace Microsoft.AspNetCore.Routing { public interface IEndpointRouteBuilder; }

            namespace Headless.Api
            {
                using Microsoft.AspNetCore.Routing;
                using Microsoft.Extensions.DependencyInjection;

                public interface IEndpointGroup { static abstract void Map(IEndpointRouteBuilder endpoints); }

                public static class GeneratedEndpointGroups
                {
                    public static void Record<T>(IServiceCollection services, params System.Type[] groups) { }

                    public static void MapUnlessMapped<T>(IEndpointRouteBuilder endpoints) where T : IEndpointGroup { }
                }
            }
            """;
        var project = await feed.WriteProjectAsync("Consumer", ["Relay"], source, AbortToken, properties);

        // when
        var build = await _RunDotNetAsync(["build", project, "-nologo"], AbortToken);

        // then
        if (error is null)
        {
            build.ExitCode.Should().Be(0, build.Output.ToString());
        }
        else
        {
            build.ExitCode.Should().NotBe(0);
            build.Output.ToString().Should().Contain(error).And.Contain("AppModule");
        }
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
    public async Task should_give_a_project_of_this_repository_the_generator_when_it_asks_for_a_module()
    {
        var analyzers = await _GetAnalyzersAsync(
            RepositoryFiles.FullPath(_EmailProject),
            "_AddHeadlessAnalyzers",
            AbortToken,
            "-p:BuildProjectReferences=false",
            "-p:GenerateHeadlessAppModule=true"
        );

        analyzers.Should().BeEquivalentTo(_AnalyzerFileName, _GeneratorFileName);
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

            foreach (var project in new[] { _CarrierProject, _EmailProject, _SmsProject })
            {
                await _PackAsync(
                    RepositoryFiles.FullPath(project),
                    "--no-build",
                    $"-p:MinVerVersionOverride={_Version}",
                    "-p:GenerateSBOM=false"
                );
            }

            await _PackAsync(
                await WriteProjectAsync("Relay", ["Headless.Emails.Abstractions"], "", CancellationToken.None),
                $"-p:Version={_Version}"
            );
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
            string properties = ""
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
                  <PropertyGroup><TargetFramework>net11.0</TargetFramework>{properties}</PropertyGroup>
                  <ItemGroup>{string.Concat(references)}</ItemGroup>
                </Project>
                """,
                cancellationToken
            );

            return project;
        }

        private async Task _PackAsync(string project, params string[] options)
        {
            var pack = await _RunDotNetAsync(
                ["pack", project, "-c", _Configuration, "-o", Feed, "-nologo", .. options],
                CancellationToken.None
            );
            pack.ExitCode.Should().Be(0, pack.Output.ToString());
        }
    }
}
