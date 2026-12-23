// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics;

namespace Tests;

public sealed class DashboardSpaTargetsTests : IDisposable
{
    private readonly string _projectDir = Path.Combine(
        Path.GetTempPath(),
        $"headless-dashboard-spa-{Guid.NewGuid():N}"
    );

    public DashboardSpaTargetsTests()
    {
        Directory.CreateDirectory(Path.Combine(_projectDir, "wwwroot", "dist"));
    }

    public void Dispose()
    {
        if (Directory.Exists(_projectDir))
        {
            Directory.Delete(_projectDir, recursive: true);
        }
    }

    [Fact]
    public async Task should_skip_spa_build_on_unchanged_build_when_optional_inputs_are_missing()
    {
        const string skippedMessage = "Skipping target \"_BuildDashboardSpa\"";

        // Like every dashboard package, this SPA has no wwwroot/index.html and no wwwroot/env.d.ts.
        var wwwroot = Path.Combine(_projectDir, "wwwroot");
        await File.WriteAllTextAsync(Path.Combine(wwwroot, "package.json"), "{}", AbortToken);
        await File.WriteAllTextAsync(Path.Combine(wwwroot, "pnpm-lock.yaml"), "", AbortToken);

        // "echo" stands in for pnpm: the test needs no Node toolchain, and it writes the build stamp itself.
        var projectPath = Path.Combine(_projectDir, "Sample.Dashboard.proj");
        await File.WriteAllTextAsync(
            projectPath,
            $"""
            <Project>
              <PropertyGroup>
                <BaseIntermediateOutputPath>obj/</BaseIntermediateOutputPath>
                <IntermediateOutputPath>obj/</IntermediateOutputPath>
                <PnpmTool>echo</PnpmTool>
                <DashboardSpaCache>false</DashboardSpaCache>
              </PropertyGroup>
              <Import Project="{Path.Combine(_FindRepoRoot(), "eng", "DashboardSpa.targets")}" />
            </Project>
            """,
            AbortToken
        );

        var firstBuild = await _BuildSpaAsync(projectPath);
        firstBuild.Should().NotContain(skippedMessage, "nothing has written the build stamp yet");

        await File.WriteAllTextAsync(Path.Combine(wwwroot, "dist", "index.html"), "", AbortToken);

        var unchangedBuild = await _BuildSpaAsync(projectPath);
        unchangedBuild.Should().Contain(skippedMessage);
    }

    private static CancellationToken AbortToken => TestContext.Current.CancellationToken;

    private async Task<string> _BuildSpaAsync(string projectPath)
    {
        var startInfo = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = _projectDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };

        foreach (var arg in (string[])["msbuild", projectPath, "-t:_BuildDashboardSpa", "-nologo", "-v:detailed"])
        {
            startInfo.ArgumentList.Add(arg);
        }

        using var process = Process.Start(startInfo)!;
        var stdoutTask = process.StandardOutput.ReadToEndAsync(AbortToken);
        var stderrTask = process.StandardError.ReadToEndAsync(AbortToken);
        await process.WaitForExitAsync(AbortToken);
        var output = await stdoutTask + Environment.NewLine + await stderrTask;

        process.ExitCode.Should().Be(0, output);

        return output;
    }

    private static string _FindRepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "headless-framework.slnx")))
            {
                return dir.FullName;
            }
        }

        throw new DirectoryNotFoundException($"Could not locate repository root above '{AppContext.BaseDirectory}'.");
    }
}
