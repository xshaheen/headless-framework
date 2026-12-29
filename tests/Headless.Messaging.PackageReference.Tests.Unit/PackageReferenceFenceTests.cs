// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics;
using System.Reflection;
using System.Xml.Linq;
using Headless.Testing.Tests;

namespace Tests;

public sealed class PackageReferenceFenceTests : TestBase
{
    // A probe builds without its dependencies, so it needs the configuration this project built them in.
    private static readonly string _Configuration = typeof(PackageReferenceFenceTests)
        .Assembly.GetCustomAttribute<AssemblyConfigurationAttribute>()!
        .Configuration;

    [Fact]
    public void should_cover_complete_current_messaging_family()
    {
        // The build copies eng/expected-packages.txt beside the test. Reading that copy keeps the manifest a declared
        // input of this project, which is what selects these tests when the manifest changes.
        var expected = File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "expected-packages.txt"))
            .Where(package =>
                package.Equals("Headless.Messaging", StringComparison.Ordinal)
                || package.StartsWith("Headless.Messaging.", StringComparison.Ordinal)
            )
            .Order(StringComparer.Ordinal)
            .ToArray();
        var references = _ReadPackageReferences("NewAllNew", "NewAllNew.csproj");

        references.Select(reference => reference.Id).Order(StringComparer.Ordinal).Should().Equal(expected);
        references.Select(reference => reference.Version).Should().AllBeEquivalentTo("$(MessagingPackageVersion)");
    }

    [Theory]
    [InlineData("QueueOnlyCannotResolveBus", "IBus")]
    [InlineData("BusOnlyCannotResolveQueue", "IQueue")]
    public async Task should_keep_bus_and_queue_abstractions_compile_time_isolated(string probeName, string missingType)
    {
        // given
        var projectPath = RepositoryFiles.FullPath(
            $"tests/Headless.Messaging.PackageReference.Tests.Unit/Probes/{probeName}/{probeName}.csproj"
        );

        // when
        var result = await _RunDotnetBuildAsync(projectPath, AbortToken);

        // then
        result.ExitCode.Should().NotBe(0);
        var output = result.Output.ToString();
        output.Should().Contain("CS0246");
        output.Should().Contain(missingType);
    }

    private static async Task<ProcessResult> _RunDotnetBuildAsync(
        string projectPath,
        CancellationToken cancellationToken
    )
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "dotnet",
            ArgumentList =
            {
                "build",
                projectPath,
                "-c",
                _Configuration,
                "-v:q",
                "-nologo",
                "/clp:ErrorsOnly",
                // The properties below would recompile the referenced projects into the output folders that every other
                // suite reads at the same time, and delete their documentation files.
                "--no-dependencies",
                "-p:NuGetAudit=false",
                "-p:RunAnalyzers=false",
                "-p:MinVerSkip=true",
                "-p:GenerateDocumentationFile=false",
                // The SDK's static graph restore can read a project before it has recorded the project's target
                // frameworks. The probe then fails with "No target frameworks specified" and never compiles.
                "-p:RestoreUseStaticGraphEvaluation=false",
            },
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };

        return await startInfo.RunAsTaskAsync(cancellationToken);
    }

    private static IReadOnlyList<PackageReference> _ReadPackageReferences(string probeName, string projectName)
    {
        var path = RepositoryFiles.FullPath(
            $"tests/Headless.Messaging.PackageReference.Tests.Unit/Probes/Compatibility/{probeName}/{projectName}"
        );
        var project = XDocument.Load(path);

        return project
            .Descendants("PackageReference")
            .Select(element => new PackageReference(
                element.Attribute("Include")?.Value
                    ?? throw new InvalidOperationException($"PackageReference in {path} has no Include."),
                element.Attribute("Version")?.Value
                    ?? throw new InvalidOperationException($"PackageReference in {path} has no Version.")
            ))
            .ToArray();
    }

    private sealed record PackageReference(string Id, string Version);
}
