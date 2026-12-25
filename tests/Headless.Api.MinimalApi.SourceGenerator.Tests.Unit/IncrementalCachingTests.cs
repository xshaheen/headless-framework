// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Api.MinimalApi.SourceGenerator;
using Headless.Testing.Tests;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;

namespace Tests;

/// <summary>
/// Proves the generator is incremental: an edit that does not change a group reuses every tracked step, and no step
/// output holds a symbol, syntax node, or compilation, which would both pin memory and defeat value comparison.
/// </summary>
public sealed class IncrementalCachingTests : TestBase
{
    private const string _GroupsPath = "groups.cs";
    private const string _UnrelatedPath = "unrelated.cs";

    private static readonly string[] _TrackedSteps = ["EndpointGroups", "AssemblyName", "ModuleModel", "Diagnostics"];

    private const string _GroupsSource = """
        using Headless.Api;
        using Microsoft.AspNetCore.Routing;

        namespace Shop;

        public sealed class OrderEndpoints : IEndpointGroup
        {
            public static void Map(IEndpointRouteBuilder endpoints) { }
        }

        public abstract class ReportedEndpoints : IEndpointGroup
        {
            public static void Map(IEndpointRouteBuilder endpoints) { }
        }
        """;

    [Fact]
    public void should_reuse_every_tracked_step_when_an_unrelated_file_changes()
    {
        var (driver, compilation) = _RunInitial();

        // The edited type has a base list, so it proves an ordinary implementation never becomes a candidate.
        var edited = _ReplaceText(
            compilation,
            _UnrelatedPath,
            "public sealed class Unrelated : System.IDisposable { public void Dispose() { } }"
        );
        var result = _Run(driver, edited);

        IncrementalGeneratorAssertions.AssertStepsReused(result, _TrackedSteps);
        IncrementalGeneratorAssertions.AssertNoSymbolsOrSyntax(result, _TrackedSteps);
    }

    [Fact]
    public void should_not_re_emit_source_when_an_edit_only_moves_groups()
    {
        var (driver, compilation) = _RunInitial();

        var edited = _ReplaceText(compilation, _GroupsPath, "// moved\n\n\n" + _GroupsSource);
        var result = _Run(driver, edited);

        // Only the reported group carries a location, so moving code refreshes its diagnostic but not the module.
        IncrementalGeneratorAssertions
            .StepReasons(result, "Diagnostics")
            .Should()
            .Contain(IncrementalStepRunReason.Modified);
        IncrementalGeneratorAssertions
            .StepReasons(result, "ModuleModel")
            .Should()
            .OnlyContain(reason =>
                reason == IncrementalStepRunReason.Cached || reason == IncrementalStepRunReason.Unchanged
            );
    }

    [Fact]
    public void should_regenerate_when_a_group_is_added()
    {
        var (driver, compilation) = _RunInitial();

        var edited = _ReplaceText(
            compilation,
            _UnrelatedPath,
            """
            public sealed class Added : Headless.Api.IEndpointGroup
            {
                public static void Map(Microsoft.AspNetCore.Routing.IEndpointRouteBuilder endpoints) { }
            }
            """
        );
        var result = _Run(driver, edited);

        result.GeneratedSources.Single().SourceText.ToString().Should().Contain("MapEndpoints<global::Added>");
    }

    private static (GeneratorDriver Driver, CSharpCompilation Compilation) _RunInitial()
    {
        var compilation = GeneratorTestHelper.CreateCompilation(
            "Caching.Endpoints",
            [(_GroupsPath, _GroupsSource), (_UnrelatedPath, "public sealed class Unrelated { }")]
        );
        var driver = GeneratorCompilation
            .CreateTrackingDriver(new EndpointsIncrementalSourceGenerator())
            .RunGenerators(compilation);

        var initial = driver.GetRunResult().Results.Single();
        initial.Exception.Should().BeNull();
        initial.Diagnostics.Should().ContainSingle();
        initial.GeneratedSources.Should().ContainSingle();
        IncrementalGeneratorAssertions.AssertNoSymbolsOrSyntax(initial, _TrackedSteps);
        return (driver, compilation);
    }

    private static GeneratorRunResult _Run(GeneratorDriver driver, Compilation compilation)
    {
        var result = driver.RunGenerators(compilation).GetRunResult().Results.Single();
        result.Exception.Should().BeNull();
        return result;
    }

    private static CSharpCompilation _ReplaceText(CSharpCompilation compilation, string path, string text)
    {
        var tree = compilation.SyntaxTrees.Single(x => string.Equals(x.FilePath, path, StringComparison.Ordinal));
        return compilation.ReplaceSyntaxTree(tree, tree.WithChangedText(SourceText.From(text)));
    }
}
