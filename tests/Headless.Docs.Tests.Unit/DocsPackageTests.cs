// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using Headless;
using Headless.Testing.Tests;

namespace Tests;

/// <summary>
/// Packs the guides as a release does and restores them as an application does, so the folder an agent is sent to
/// is the one a consumer really gets. <c>scripts/verify-packages.sh</c> checks the links inside the released
/// package.
/// </summary>
public sealed class DocsPackageTests(DocsPackageTests.PackageFeed feed)
    : TestBase,
        IClassFixture<DocsPackageTests.PackageFeed>
{
    private const string _DocsProject = "src/Headless.Docs/Headless.Docs.csproj";
    private const string _ChecksProject = "src/Headless.Checks/Headless.Checks.csproj";
    private const string _GuidesPattern = "docs/llms/**/*.md";

    // The configuration this test was built in is the one whose build output exists to pack.
    private static readonly string _Configuration = typeof(DocsPackageTests)
        .Assembly.GetCustomAttribute<AssemblyConfigurationAttribute>()!
        .Configuration;

    [Fact]
    public void should_pack_every_guide_where_the_repository_keeps_it()
    {
        using var package = ZipFile.OpenRead(feed.PackagePath("Headless.Docs"));
        var entries = package.Entries.Select(entry => entry.FullName).ToList();

        entries
            .Where(name => name.StartsWith("docs/", StringComparison.Ordinal))
            .Should()
            .BeEquivalentTo(RepositoryFiles.Scan(_GuidesPattern));
        entries.Should().Contain("buildTransitive/Headless.Docs.props");
        entries.Should().NotContain(name => name.EndsWith(".dll", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("Headless.Docs")] // directly
    [InlineData("Headless.Checks")] // only through a package that depends on it
    public async Task should_tell_a_consumer_where_the_guides_are(string package)
    {
        var project = await feed.WriteConsumerAsync(package, AbortToken);
        var restore = await _RunDotNetAsync(["restore", project], AbortToken);
        restore.ExitCode.Should().Be(0, restore.Output.ToString());

        var property = await _RunDotNetAsync(["msbuild", project, "-getProperty:HeadlessDocsPath"], AbortToken);

        property.ExitCode.Should().Be(0, property.Output.ToString());
        var path = string.Concat(
                property.Output.Where(line => line.Type is ProcessOutputType.StandardOutput).Select(line => line.Text)
            )
            .Trim();
        path.Should().EndWith(Path.DirectorySeparatorChar.ToString());
        File.Exists(Path.Combine(path, "index.md")).Should().BeTrue($"'{path}' should hold the index");
    }

    private static Task<ProcessResult> _RunDotNetAsync(string[] arguments, CancellationToken cancellationToken)
    {
        // The project's folder decides which global.json and nuget.config apply.
        return ProcessHelper.RunAsTaskAsync(
            "dotnet",
            [.. arguments],
            Path.GetDirectoryName(arguments[1]),
            cancellationToken
        );
    }

    /// <summary>A folder outside the repository with the packages under test as its only package source.</summary>
    public sealed class PackageFeed : IAsyncLifetime
    {
        // Never published, so a restore that reached another source could not satisfy it.
        private const string _Version = "0.0.1-delivery";

        private readonly string _root = Path.Combine(Path.GetTempPath(), $"headless-docs-{Guid.NewGuid():N}");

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

            foreach (var project in new[] { _DocsProject, _ChecksProject })
            {
                var pack = await _RunDotNetAsync(
                    [
                        "pack",
                        RepositoryFiles.FullPath(project),
                        "-c",
                        _Configuration,
                        "-o",
                        Feed,
                        "-nologo",
                        "--no-build",
                        $"-p:MinVerVersionOverride={_Version}",
                        "-p:GenerateSBOM=false",
                    ],
                    CancellationToken.None
                );
                pack.ExitCode.Should().Be(0, pack.Output.ToString());
            }
        }

        public ValueTask DisposeAsync()
        {
            Directory.Delete(_root, recursive: true);

            return ValueTask.CompletedTask;
        }

        /// <summary>Writes an application, in its own folder, that references <paramref name="package"/>.</summary>
        public async Task<string> WriteConsumerAsync(string package, CancellationToken cancellationToken)
        {
            var folder = Directory.CreateDirectory(Path.Combine(_root, package)).FullName;
            var project = Path.Combine(folder, "Consumer.csproj");
            await File.WriteAllTextAsync(
                project,
                $"""
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
                  <ItemGroup><PackageReference Include="{package}" Version="{_Version}" /></ItemGroup>
                </Project>
                """,
                cancellationToken
            );

            return project;
        }
    }
}
