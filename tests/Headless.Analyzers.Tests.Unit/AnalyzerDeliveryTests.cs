// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using System.Text.Json;
using Headless;
using Headless.Primitives;
using Headless.Testing.Tests;

namespace Tests;

/// <summary>
/// Proves which projects get the analyzers and the module generator, with the packages a consumer restores and with the project references this
/// repository builds with. The two paths share no MSBuild code, so neither proves the other.
/// </summary>
[Collection<PackageFeedCollection>]
public sealed class AnalyzerDeliveryTests(AnalyzerDeliveryTests.PackageFeed feed) : TestBase
{
    private const string _GeneratorFileName = "Headless.Modules.Generator.dll";
    private const string _CarrierProject = "src/Headless.Checks/Headless.Checks.csproj";
    private const string _DocsProject = "src/Headless.Docs/Headless.Docs.csproj";
    private const string _EmailProject = "src/Headless.Emails.Abstractions/Headless.Emails.Abstractions.csproj";
    private const string _PrimitivesProject = "src/Headless.Primitives/Headless.Primitives.csproj";
    private const string _PrimitivesAbstractionsProject =
        "src/Headless.Primitives.Generator.Abstractions/Headless.Primitives.Generator.Abstractions.csproj";
    private const string _SmsProject = "src/Headless.Sms.Abstractions/Headless.Sms.Abstractions.csproj";

    // What every project gets beside the module generator.
    private static readonly string[] _AnalyzerFileNames =
    [
        "Headless.Analyzers.dll",
        "Headless.Analyzers.CodeFixes.dll",
    ];

    // The jobs contracts and every package they bring.
    private static readonly string[] _JobsProjects =
    [
        "src/Headless.UnitOfWork.Abstractions/Headless.UnitOfWork.Abstractions.csproj",
        "src/Headless.Reliability.Abstractions/Headless.Reliability.Abstractions.csproj",
        "src/Headless.Fencing.Abstractions/Headless.Fencing.Abstractions.csproj",
        "src/Headless.Jobs.Abstractions/Headless.Jobs.Abstractions.csproj",
    ];

    // The configuration this test was built in is the one whose build output exists to pack and resolve.
    private static readonly string _Configuration = typeof(AnalyzerDeliveryTests)
        .Assembly.GetCustomAttribute<AssemblyConfigurationAttribute>()!
        .Configuration;

    [Fact]
    public void should_pack_the_analyzers_outside_the_folder_nuget_loads_by_itself()
    {
        using var package = ZipFile.OpenRead(feed.PackagePath("Headless.Checks"));
        var entries = package.Entries.Select(entry => entry.FullName).ToList();

        entries
            .Should()
            .Contain(["buildTransitive/Headless.Checks.targets", "buildTransitive/Headless.AppMap.targets"]);
        entries
            .Where(name => name.StartsWith("tools/", StringComparison.Ordinal))
            .Should()
            .BeEquivalentTo([
                .. _AnalyzerFileNames.Append(_GeneratorFileName).Select(name => $"tools/roslyn/{name}"),
                "tools/app-map/Headless.AppMap.Generator.dll",
                "tools/app-map/Headless.AppMap.Generator.runtimeconfig.json",
            ]);
        entries.Should().NotContain(name => name.StartsWith("analyzers/", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("Relay")] // only through a library that references only the email abstractions
    [InlineData("Relay;Headless.Emails.Abstractions;Headless.Sms.Abstractions;Headless.Checks")] // by several paths
    [InlineData("Headless.Checks")] // directly
    public async Task should_give_a_package_consumer_each_analyzer_once(string packages)
    {
        var project = await feed.WriteProjectAsync("Consumer", packages.Split(';'), "", AbortToken);

        var restore = await RunDotNetAsync(["restore", project], AbortToken);
        restore.ExitCode.Should().Be(0, restore.Output.ToString());

        (await _GetAnalyzersAsync(project, "ResolveLockFileAnalyzers", AbortToken))
            .Should()
            .BeEquivalentTo([.. _AnalyzerFileNames, _GeneratorFileName]);
    }

    [Fact]
    public async Task should_warn_the_build_of_an_indirect_consumer_that_ignores_a_send()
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

        var build = await RunDotNetAsync(["build", project, "-nologo"], AbortToken);

        build.ExitCode.Should().Be(0, build.Output.ToString());
        build.Output.ToString().Should().Contain("warning HF3001").And.Contain("check Success or FailureError");
    }

    [Fact]
    public async Task should_preserve_must_use_attribute_across_a_packed_library_and_warn_a_consumer_build()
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

        var build = await RunDotNetAsync(["build", consumerProject, "-nologo"], AbortToken);

        build.ExitCode.Should().Be(0, build.Output.ToString());
        build
            .Output.ToString()
            .Should()
            .Contain("warning HF3001")
            .And.Contain("inspect Status before continuing")
            .And.Contain("use the computed token");
    }

    [Fact]
    public async Task should_warn_a_consumer_that_cancels_a_job_on_its_own_inside_a_unit()
    {
        const string source = """
            using System;
            using System.Threading.Tasks;
            using Headless.Jobs;
            using Headless.UnitOfWork;

            public sealed class CancelOrder(IJobScheduler scheduler)
            {
                public Task HandleAsync(IUnitOfWork unit, Guid reminderId) => scheduler.CancelAsync(reminderId);
            }
            """;
        var project = await feed.WriteProjectAsync("Consumer", ["Headless.Jobs.Abstractions"], source, AbortToken);

        // A plain build with no .editorconfig, and no warning about the assembly that holds only code fixes.
        var build = await RunDotNetAsync(["build", project, "-nologo"], AbortToken);

        build.ExitCode.Should().Be(0, build.Output.ToString());
        var warnings = build
            .Output.Select(line => line.Text)
            .Where(text => text.Contains("warning ", StringComparison.Ordinal))
            .ToArray();

        warnings
            .Should()
            .NotBeEmpty(build.Output.ToString())
            .And.OnlyContain(text => text.Contains("warning HF2008", StringComparison.Ordinal));
    }

    [Fact]
    public async Task should_warn_an_indirect_consumer_that_maps_a_raw_result_once()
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

        // 'dotnet build' prints every warning again in a summary, which would hide a rule that ran twice.
        var build = await RunDotNetAsync(["msbuild", project, "-restore", "-nologo", "-clp:NoSummary"], AbortToken);

        build.ExitCode.Should().Be(0, build.Output.ToString());
        build
            .Output.Select(line => line.Text)
            .Where(text => text.Contains("warning ", StringComparison.Ordinal))
            .Should()
            .ContainSingle(build.Output.ToString())
            .Which.Should()
            .Contain("warning HE004");
    }

    [Theory]
    [InlineData("public sealed partial class AppModule : IModule;", null)]
    [InlineData("internal sealed partial class AppModule : IModule;", null)]
    [InlineData(
        "public sealed class AppModule : IModule { public static void Register(Microsoft.Extensions.DependencyInjection.IServiceCollection services) { } }",
        null
    )]
    [InlineData("", "error CS0234")]
    [InlineData("public sealed class AppModule : IModule;", "error HA009")]
    [InlineData(
        "public sealed partial class AppModule : IModule { public static void Register(Microsoft.Extensions.DependencyInjection.IServiceCollection services) { } }",
        "error HA009"
    )]
    public async Task should_generate_the_module_that_a_consumer_declares(string declaration, string? error)
    {
        // given a project that adds its own module, beside stand-ins for the endpoint package and ASP.NET Core
        var source = """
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

            namespace Consumer
            {
                public sealed class Marker;

                DECLARATION
            }

            namespace Microsoft.AspNetCore.Routing { public interface IEndpointRouteBuilder; }

            namespace Headless.Api
            {
                using Microsoft.AspNetCore.Routing;
                using Microsoft.Extensions.DependencyInjection;

                public interface IEndpointGroup { static abstract void Map(IEndpointRouteBuilder endpoints); }

                public static class GeneratedEndpointGroups
                {
                    public static void Record(IServiceCollection services, System.Action<IEndpointRouteBuilder> map, params System.Type[] groups) { }

                    public static void Map<T>(IEndpointRouteBuilder endpoints) where T : IEndpointGroup { }
                }
            }
            """;
        var project = await feed.WriteProjectAsync(
            "Consumer",
            ["Relay"],
            source.Replace("DECLARATION", declaration, StringComparison.Ordinal),
            AbortToken
        );

        // when
        var build = await RunDotNetAsync(["build", project, "-nologo"], AbortToken);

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

    [Fact]
    public async Task should_build_the_module_of_a_project_with_jobs_that_references_only_the_jobs_abstractions()
    {
        // given a recurring job, whose cron expression the generator parses inside the compiler
        const string source = """
            using Headless.Primitives;
            using System.Threading;
            using System.Threading.Tasks;
            using Headless.Hosting;
            using Headless.Jobs;

            [Job("consumer.sweep", Cron = "0 */5 * * * *")]
            public sealed class Sweep : IJob
            {
                public ValueTask<Result> ExecuteAsync(JobContext context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
            }

            public static class Host
            {
                public static void Configure(Microsoft.Extensions.DependencyInjection.IServiceCollection services) =>
                    services.AddModule<Consumer.AppModule>();

                public static void Registers<T>() where T : IJobsModule { }

                public static void Prove() => Registers<Consumer.AppModule>();
            }

            namespace Consumer
            {
                public sealed partial class AppModule : IModule;
            }
            """;
        var project = await feed.WriteProjectAsync(
            "Consumer",
            ["Headless.Jobs.Abstractions"],
            source,
            AbortToken,
            properties: "<TreatWarningsAsErrors>true</TreatWarningsAsErrors>"
        );

        // when
        var build = await RunDotNetAsync(["build", project, "-nologo"], AbortToken);

        // then
        build.ExitCode.Should().Be(0, build.Output.ToString());
    }

    [Theory]
    [InlineData("", "", "warning HA021")]
    [InlineData("<IsTestProject>true</IsTestProject>", "", null)]
    [InlineData("<IsTestingPlatformApplication>true</IsTestingPlatformApplication>", "", null)]
    [InlineData(
        "",
        """[assembly: Headless.Hosting.HostCheckExemption("HA021", typeof(Orders.AppModule), "Another host runs it.")]""",
        null
    )]
    public async Task should_check_in_the_build_of_a_host_what_its_projects_declare(
        string properties,
        string exemption,
        string? warning
    )
    {
        // given a project with a job, and a host that adds its own module only
        const string job = """
            [Headless.Jobs.Job("PROJECT.sweep")]
            public sealed class Sweep : Headless.Jobs.IJob
            {
                public System.Threading.Tasks.ValueTask<Headless.Primitives.Result> ExecuteAsync(
                    Headless.Jobs.JobContext context,
                    System.Threading.CancellationToken cancellationToken
                ) => new(Headless.Primitives.Result.Success);
            }
            """;
        var library = await feed.WriteProjectAsync(
            "Orders",
            ["Headless.Jobs.Abstractions"],
            "namespace Orders;\npublic sealed partial class AppModule : Headless.Hosting.IModule;\n"
                + job.Replace("PROJECT", "orders", StringComparison.Ordinal),
            AbortToken
        );
        var host = await feed.WriteProjectAsync(
            "Consumer",
            ["Headless.Jobs.Abstractions"],
            $$"""
            using Headless.Hosting;
            {{exemption}}

            Microsoft.Extensions.DependencyInjection.IServiceCollection services = null!;
            services.AddModule<Consumer.AppModule>();

            {{job.Replace("PROJECT", "consumer", StringComparison.Ordinal)}}

            namespace Consumer
            {
                public sealed partial class AppModule : IModule;
            }
            """,
            AbortToken,
            $"""<ProjectReference Include="{library}" />""",
            $"<OutputType>Exe</OutputType>{properties}"
        );

        // when
        var build = await RunDotNetAsync(["build", host, "-nologo"], AbortToken);

        // then
        build.ExitCode.Should().Be(0, build.Output.ToString());

        if (warning is null)
        {
            build.Output.ToString().Should().NotContain("HA0");
        }
        else
        {
            build.Output.ToString().Should().Contain(warning).And.Contain("services.AddModule<Orders.AppModule>()");
        }
    }

    [Theory]
    [InlineData(_EmailProject)]
    [InlineData("tests/Headless.Analyzers.Tests.Unit/Headless.Analyzers.Tests.Unit.csproj")]
    public async Task should_give_a_project_of_this_repository_the_analyzers_and_the_generator_once(string project)
    {
        var analyzers = await _GetAnalyzersAsync(
            RepositoryFiles.FullPath(project),
            "_AddHeadlessAnalyzers",
            AbortToken,
            "-p:BuildProjectReferences=false"
        );

        analyzers.Should().BeEquivalentTo([.. _AnalyzerFileNames, _GeneratorFileName]);
    }

    [Fact]
    public async Task should_find_the_analyzer_when_the_carrier_is_packed_for_one_framework()
    {
        var result = await RunDotNetAsync(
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
        var result = await RunDotNetAsync(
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

    internal static Task<ProcessResult> RunDotNetAsync(
        IEnumerable<string> arguments,
        CancellationToken cancellationToken
    )
    {
        var arg = arguments.ToList();

        // The project's folder decides which global.json and nuget.config apply.
        var start = new ProcessStartInfo("dotnet", arg)
        {
            WorkingDirectory = Path.GetDirectoryName(arg[1]),
            UseShellExecute = false,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
        };

        // MSBuild reads a variable as a property, so the one that CI sets would choose the configuration of the build.
        start.Environment.Remove("CONFIGURATION");

        return start.RunAsTaskAsync(cancellationToken);
    }

    /// <summary>A folder outside the repository with the packages under test as its only package source.</summary>
    public sealed class PackageFeed : IAsyncLifetime
    {
        // Never published, so a restore that reached another source could not satisfy it.
        private const string _Version = "0.0.1-delivery";

        // A shell would replace the name of a variable in a path that a build step does not protect.
        private readonly string _root = Path.Combine(
            Path.GetTempPath(),
            $"headless-analyzers-$HOME-{Guid.NewGuid():N}"
        );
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
                _DocsProject,
                _EmailProject,
                _PrimitivesAbstractionsProject,
                _PrimitivesProject,
                _SmsProject,
                .. _JobsProjects,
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
            string items = "",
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
            var pack = await RunDotNetAsync(
                ["pack", project, "-c", _Configuration, "-o", Feed, "-nologo", .. options],
                cancellationToken
            );
            pack.ExitCode.Should().Be(0, pack.Output.ToString());
        }
    }
}
