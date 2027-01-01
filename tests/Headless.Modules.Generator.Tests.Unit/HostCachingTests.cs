// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Modules.Generator;
using Headless.Modules.Generator.Host;
using Headless.Testing.Tests;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;

namespace Tests;

/// <summary>Proves an ordinary edit in a host checks nothing again, and that no step keeps a symbol of a reference.</summary>
public sealed class HostCachingTests : TestBase
{
    private const string _Source = """
        [assembly: HostCheckExemption("HA021", typeof(Shop.Reports.AppModule), "Another host runs it.")]
        [assembly: HostCheckExemption("HA021", "Gone", "It was deleted.")]

        IServiceCollection services = new ServiceCollection();
        services.AddModule<Shop.Orders.AppModule>().AddModule<Shop.Host.AppModule>(); // comment
        await ((ISender)null!).Send(new Shop.Orders.CloseOrder());

        public sealed record Ping : IRequest;
        public sealed class PingHandler : IRequestHandler<Ping>
        {
            public ValueTask<Result> HandleAsync(Ping request, CancellationToken cancellationToken) => default;
        }
        """;

    private static readonly string[] _CheckSteps =
    [
        AppModuleGenerator.TrackingNames.ProjectUses,
        HostStep.TrackingNames.HostReferences,
        HostStep.TrackingNames.HostAssemblies,
        HostStep.TrackingNames.HostPipeline,
        HostStep.TrackingNames.HostReport,
    ];

    private static readonly string[] _Steps =
    [
        AppModuleGenerator.TrackingNames.RoleClasses,
        .. AppModuleGenerator.Sections.Select(section => AppModuleGenerator.TrackingNames.Output(section.Name)),
        .. AppModuleGenerator.Sections.Select(section => AppModuleGenerator.TrackingNames.Source(section.Name)),
        AppModuleGenerator.TrackingNames.Module,
        AppModuleGenerator.TrackingNames.Facts,
        AppModuleGenerator.TrackingNames.Diagnostics,
        .. _CheckSteps,
        HostStep.TrackingNames.HostExemptions,
        HostStep.TrackingNames.HostDiagnostics,
    ];

    private static readonly MetadataReference[] _References =
    [
        HostTestProjects.Library(
            "Shop.Orders",
            """
            namespace Shop.Orders;
            public sealed record PlaceOrder : IRequest;
            public sealed record CloseOrder : IRequest;
            """ + HostTestProjects.Handler("PlaceOrder")
        ),
        HostTestProjects.Library(
            "Shop.Reports",
            "namespace Shop.Reports; public sealed record MakeReport : IRequest;"
                + HostTestProjects.Handler("MakeReport")
        ),
    ];

    [Fact]
    public void should_reuse_every_step_when_a_comment_changes_in_the_host()
    {
        var (first, edited) = _Edit(source => source.Replace("// comment", "// changed", StringComparison.Ordinal));

        first.Diagnostics.Select(diagnostic => diagnostic.Id).Should().Equal("HA022", "HA024");
        IncrementalGeneratorAssertions.AssertNoSymbolsOrSyntax(first, _Steps);
        IncrementalGeneratorAssertions.AssertStepsReused(edited, _Steps);
        edited.Diagnostics.Select(diagnostic => diagnostic.Id).Should().Equal("HA022", "HA024");
    }

    [Fact]
    public void should_move_a_report_and_check_nothing_again_when_an_exemption_moves()
    {
        var (_, edited) = _Edit(static source => "// moved\n" + source);

        IncrementalGeneratorAssertions.AssertStepsReused(edited, _CheckSteps);
        edited
            .Diagnostics.Should()
            .ContainSingle(diagnostic => diagnostic.Id == "HA024")
            .Which.Location.GetLineSpan()
            .StartLinePosition.Line.Should()
            .Be(2);
    }

    [Fact]
    public void should_check_again_when_the_host_stops_adding_a_module()
    {
        var (_, edited) = _Edit(static source =>
            source.Replace(".AddModule<Shop.Host.AppModule>()", "", StringComparison.Ordinal)
        );

        edited.Diagnostics.Select(diagnostic => diagnostic.Id).Should().Equal("HA021", "HA022", "HA024");
    }

    private static (GeneratorRunResult First, GeneratorRunResult Edited) _Edit(Func<string, string> edit)
    {
        var compilation = HostTestProjects.Compile("Shop.Host", _Source, _References, OutputKind.ConsoleApplication);
        var driver = HostTestProjects.Drive(compilation, out _);
        var tree = compilation.SyntaxTrees.Single(tree => tree.FilePath is "Shop.Host.cs");
        var edited = compilation.ReplaceSyntaxTree(tree, tree.WithChangedText(SourceText.From(edit(_Source))));

        return (_ResultOf(driver), _ResultOf(driver.RunGenerators(edited)));
    }

    private static GeneratorRunResult _ResultOf(GeneratorDriver driver)
    {
        var result = driver.GetRunResult().Results.Single();
        result.Exception.Should().BeNull();
        return result;
    }
}
