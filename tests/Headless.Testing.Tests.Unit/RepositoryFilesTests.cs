// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Testing.Tests;

namespace Tests;

public sealed class RepositoryFilesTests : TestBase
{
    [Fact]
    public void should_list_the_files_a_declared_scan_matches_without_build_output()
    {
        var files = RepositoryFiles.Scan("tests/**/*.cs");

        files.Should().Contain("tests/RepositoryFiles.cs", "** also matches no directory");
        files.Should().Contain($"tests/Headless.Testing.Tests.Unit/{nameof(RepositoryFilesTests)}.cs");
        files.Should().NotContain(file => file.Contains("/obj/", StringComparison.Ordinal));
    }

    [Fact]
    public void should_refuse_a_scan_the_project_does_not_declare()
    {
        var act = () => RepositoryFiles.Scan("docs/**/*.md");

        act.Should().Throw<InvalidOperationException>().WithMessage("*does not declare 'docs/*in <RepositoryScans>*");
    }

    [Theory]
    [InlineData("tests/Headless.Testing.Tests.Unit/Headless.Testing.Tests.Unit.csproj")] // the project's own file
    [InlineData("src/Headless.Testing/Headless.Testing.csproj")] // a file of a project it references
    [InlineData("tests/Headless.Caching.Tests.Harness/CacheConformanceTestsBase.cs")] // a file its scan matches
    public void should_find_a_file_whose_change_runs_the_project(string file)
    {
        File.Exists(RepositoryFiles.FullPath(file)).Should().BeTrue();
    }

    [Theory]
    [InlineData("docs/llms/index.md")]
    [InlineData("src/Headless.Caching.Abstractions/Headless.Caching.Abstractions.csproj")]
    public void should_refuse_a_file_whose_change_does_not_run_the_project(string file)
    {
        var act = () => RepositoryFiles.FullPath(file);

        act.Should().Throw<InvalidOperationException>().WithMessage($"*does not declare '{file}'*");
    }
}
