// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Modules.SourceGenerator;
using Headless.Modules.SourceGenerator.NeededClasses;
using Headless.Testing.Tests;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;

namespace Tests;

/// <summary>
/// Proves the generator is incremental, per section: an edit that does not change a declaration reuses every tracked step,
/// and no step output holds a symbol, syntax node, or compilation, which would pin memory and defeat value comparison.
/// </summary>
public sealed class IncrementalCachingTests : TestBase
{
    private const string _GroupsPath = "groups.cs";
    private const string _UnrelatedPath = "unrelated.cs";

    // Every section joins this list through the generator's own, so a new section is covered without a change here.
    private static readonly string[] _SourceSteps =
    [
        .. AppModuleGenerator.Sections.Select(section => AppModuleGenerator.TrackingNames.Source(section.Name)),
        AppModuleGenerator.TrackingNames.Module,
        AppModuleGenerator.TrackingNames.Facts,
    ];

    private static readonly string[] _TrackedSteps =
    [
        AppModuleGenerator.TrackingNames.RoleClasses,
        .. AppModuleGenerator.Sections.Select(section => AppModuleGenerator.TrackingNames.Output(section.Name)),
        .. _SourceSteps,
        AppModuleGenerator.TrackingNames.Diagnostics,
    ];

    private const string _GroupsSource = """
        using Headless.Api;
        using Microsoft.AspNetCore.Routing;

        namespace Shop;

        public sealed class OrderEndpoints : IEndpointGroup
        {
            public static void Map(IEndpointRouteBuilder endpoints) { /* body */ }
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
    public void should_not_re_emit_source_when_the_body_of_a_group_changes()
    {
        var (driver, compilation) = _RunInitial();

        var edited = _ReplaceText(
            compilation,
            _GroupsPath,
            _GroupsSource.Replace("/* body */", "_ = endpoints.ServiceProvider;", StringComparison.Ordinal)
        );
        var result = _Run(driver, edited);

        IncrementalGeneratorAssertions.AssertStepsReused(result, _SourceSteps);
    }

    [Fact]
    public void should_reuse_every_tracked_step_when_a_comment_changes_beside_classes_the_module_registers()
    {
        // given
        const string source = """
            using System.Threading;
            using System.Threading.Tasks;
            using FluentValidation;
            using Headless.Mediator;
            using Headless.Permissions;
            using Microsoft.AspNetCore.Mvc;
            using Microsoft.Extensions.DependencyInjection;

            namespace Shop;

            public sealed record Place(int Id) : IRequest;
            public sealed class Pricing(Rates rates) { public object Rates => rates; }
            public sealed class Rates;
            public sealed class Counter;
            public sealed class PlaceHandler(Pricing pricing, Counter counter) : IRequestHandler<Place>
            {
                public ValueTask Handle(Place request, CancellationToken token) => default; // comment
            }
            public sealed class PlaceRules : AbstractValidator<Place>;
            public sealed class Permissions : IPermissionDefinitionProvider
            {
                public void Define(IPermissionDefinitionContext context) { }
            }
            public static class Keys { public static readonly Permission Edit = new("Orders.Edit"); }
            public static class Setup
            {
                public static void Add(IServiceCollection services) => services.AddSingleton<Counter>();
                public static string Get([FromServices] Pricing pricing) => "";
            }
            """;
        var compilation = GeneratorTestHelper.CreateCompilation("Shop.App", [(_GroupsPath, source)]);
        var driver = _CreateDriver(AppModuleGenerator.Sections).RunGenerators(compilation, AbortToken);
        GeneratorTestHelper
            .HintNames(driver)
            .Should()
            .Contain([
                "AppModule.Validators.g.cs",
                "AppModule.DefinitionProviders.g.cs",
                "AppModule.DefinitionKeys.g.cs",
                "AppModule.NeededClasses.g.cs",
            ]);

        // when
        var result = _Run(
            driver,
            _ReplaceText(compilation, _GroupsPath, source.Replace("// comment", "// changed", StringComparison.Ordinal))
        );

        // then
        string[] steps =
        [
            .. _TrackedSteps,
            AppModuleGenerator.TrackingNames.HandRegistrations,
            NeededClassSection.TrackingNames.InjectedParameters,
            NeededClassSection.TrackingNames.NeededClasses,
        ];
        IncrementalGeneratorAssertions.AssertStepsReused(result, steps);
        IncrementalGeneratorAssertions.AssertNoSymbolsOrSyntax(result, steps);
    }

    [Fact]
    public void should_register_a_needed_class_again_when_only_its_own_file_changes()
    {
        // given - the class with the role stays as it is, and the class it needs starts to count
        const string handler = """
            namespace Shop;
            public sealed class Rules(Pricing pricing) : FluentValidation.AbstractValidator<string>;
            """;
        var compilation = GeneratorTestHelper.CreateCompilation(
            "Shop.App",
            [(_GroupsPath, handler), (_UnrelatedPath, "namespace Shop; public sealed class Pricing;")]
        );
        var driver = _CreateDriver(AppModuleGenerator.Sections).RunGenerators(compilation, AbortToken);

        // when
        var result = _Run(
            driver,
            _ReplaceText(
                compilation,
                _UnrelatedPath,
                "namespace Shop; public sealed class Pricing { private int _count; public int Next() => ++_count; }"
            )
        );

        // then
        result.Diagnostics.Should().ContainSingle(diagnostic => diagnostic.Id == "HA018");
        result.GeneratedSources.Should().NotContain(source => source.HintName == "AppModule.NeededClasses.g.cs");
    }

    [Fact]
    public void should_not_re_emit_a_section_when_another_section_changes()
    {
        // given
        var compilation = GeneratorTestHelper.CreateCompilation(
            "Shop.App",
            [
                (_GroupsPath, _GroupsSource),
                ("plugins.cs", "namespace Shop; public interface IPlugin<T>;"),
                (_UnrelatedPath, ""),
            ]
        );
        var driver = _CreateDriver([.. AppModuleGenerator.Sections, new PluginSection(hasSource: true)])
            .RunGenerators(compilation, AbortToken);

        // when
        var edited = _ReplaceText(compilation, _UnrelatedPath, "public sealed class Printer : Shop.IPlugin<int>;");
        var result = _Run(driver, edited);

        // then
        IncrementalGeneratorAssertions.AssertStepsReused(result, ["EndpointsOutput", "EndpointsSource"]);
        IncrementalGeneratorAssertions
            .StepReasons(result, "PluginsSource")
            .Should()
            .Contain(IncrementalStepRunReason.Modified);
        IncrementalGeneratorAssertions
            .StepReasons(result, "Module")
            .Should()
            .Contain(IncrementalStepRunReason.Modified);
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
        IncrementalGeneratorAssertions.AssertStepsReused(result, _SourceSteps);
    }

    [Fact]
    public void should_not_re_emit_the_keys_when_an_edit_only_moves_them()
    {
        const string keys =
            "public static class Keys { public static readonly Headless.Permissions.Permission Edit = new(\"Orders.Edit\"); }";
        var compilation = GeneratorTestHelper.CreateCompilation(
            "Shop.App",
            [(_GroupsPath, _GroupsSource), (_UnrelatedPath, keys)]
        );
        var driver = _CreateDriver(AppModuleGenerator.Sections).RunGenerators(compilation, AbortToken);

        var result = _Run(driver, _ReplaceText(compilation, _UnrelatedPath, "// moved\n\n" + keys));

        IncrementalGeneratorAssertions.AssertStepsReused(result, ["DefinitionKeysOutput", .. _SourceSteps]);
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

        result
            .GeneratedSources.Single(source =>
                string.Equals(source.HintName, "AppModule.Endpoints.g.cs", StringComparison.Ordinal)
            )
            .SourceText.ToString()
            .Should()
            .Contain("GeneratedEndpointGroups.Map<global::Added>(endpoints)");
        // The module calls the section, whatever the section holds.
        IncrementalGeneratorAssertions.AssertStepsReused(result, ["Module"]);
    }

    private static (GeneratorDriver Driver, CSharpCompilation Compilation) _RunInitial()
    {
        var compilation = GeneratorTestHelper.CreateCompilation(
            "Caching.Endpoints",
            [(_GroupsPath, _GroupsSource), (_UnrelatedPath, "public sealed class Unrelated { }")]
        );
        var driver = _CreateDriver(AppModuleGenerator.Sections).RunGenerators(compilation);

        var initial = driver.GetRunResult().Results.Single();
        initial.Exception.Should().BeNull();
        initial.Diagnostics.Should().ContainSingle();
        initial.GeneratedSources.Should().HaveCount(3);
        IncrementalGeneratorAssertions.AssertNoSymbolsOrSyntax(initial, _TrackedSteps);
        return (driver, compilation);
    }

    private static GeneratorDriver _CreateDriver(ImmutableArray<ModuleSection> sections) =>
        GeneratorCompilation.CreateTrackingDriver(
            new AppModuleGenerator(sections),
            GeneratorTestHelper.Options("true")
        );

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
