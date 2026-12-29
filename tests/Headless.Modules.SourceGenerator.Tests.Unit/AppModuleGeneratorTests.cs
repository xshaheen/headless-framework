// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Modules.SourceGenerator;
using Headless.SourceGenerators;
using Headless.Testing.Tests;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Tests;

/// <summary>
/// Covers what every section relies on: when a project gets a module, how sections join, and the rules of the module
/// itself. The second section is a test double, which also proves that a section joins without a change to another one.
/// </summary>
public sealed class AppModuleGeneratorTests : TestBase
{
    private const string _Group =
        "public sealed class OrderEndpoints : Headless.Api.IEndpointGroup { public static void Map(Microsoft.AspNetCore.Routing.IEndpointRouteBuilder endpoints) { } }";

    private const string _Plugin = "public sealed class Printer(System.TimeProvider clock) : Shop.IPlugin<int>;";

    private const string _PluginInterface = "public interface IPlugin<T>;";

    [Theory]
    [InlineData("false")]
    [InlineData("False")]
    [InlineData("")]
    [InlineData(null)]
    public void should_emit_and_report_nothing_when_the_project_does_not_ask_for_a_module(string? property)
    {
        // given a mappable group, one that a rule reports, and a class with the module's name
        var compilation = _Compile(
            "Orders.Api",
            _Group,
            "file sealed class Local : Headless.Api.IEndpointGroup { public static void Map(Microsoft.AspNetCore.Routing.IEndpointRouteBuilder endpoints) { } }",
            "namespace Orders.Api { public sealed class AppModule; }"
        );

        // when
        var driver = GeneratorTestHelper.Run(compilation, out _, property: property);

        // then
        GeneratorTestHelper.HintNames(driver).Should().BeEmpty();
        driver.GetRunResult().Diagnostics.Should().BeEmpty();
    }

    [Fact]
    public void should_write_the_same_module_on_one_thread_and_on_several()
    {
        // given groups that reach their role through an interface of another file
        var compilation = _Compile(
            "Orders.Api",
            [
                _Group,
                "namespace Shop.Base { public interface IShopGroup : Headless.Api.IEndpointGroup; }",
                .. Enumerable
                    .Range(0, 40)
                    .Select(i =>
                        $"namespace Shop.F{i % 7} {{ public sealed class Group{i} : Shop.Base.IShopGroup {{ public static void Map(Microsoft.AspNetCore.Routing.IEndpointRouteBuilder endpoints) {{ }} }} }}"
                    ),
            ]
        );

        // when
        var several = GeneratorTestHelper.Run(compilation, out _);
        var one = GeneratorTestHelper.Run(
            compilation.WithOptions(compilation.Options.WithConcurrentBuild(false)),
            out _
        );

        // then
        compilation.Options.ConcurrentBuild.Should().BeTrue();
        _Written(several).Should().Contain(source => source.Contains("Group39")).And.Equal(_Written(one));
    }

    private static IEnumerable<string> _Written(GeneratorDriver driver) =>
        driver.GetRunResult().Results.Single().GeneratedSources.Select(source => source.SourceText.ToString());

    [Theory]
    [InlineData("true", Accessibility.Public)]
    [InlineData("internal", Accessibility.Internal)]
    [InlineData(" Internal ", Accessibility.Internal)]
    public void should_give_the_module_the_accessibility_the_project_asks_for(string property, Accessibility expected)
    {
        // when
        var driver = GeneratorTestHelper.Run(_Compile("Orders.Api", _Group), out var output, property: property);

        // then
        driver.GetRunResult().Diagnostics.Should().BeEmpty();
        GeneratorTestHelper.Errors(output.GetDiagnostics(AbortToken)).Should().BeEmpty();
        output.GetTypeByMetadataName("Orders.Api.AppModule")!.DeclaredAccessibility.Should().Be(expected);
    }

    [Fact]
    public void should_report_a_property_value_that_means_nothing_and_still_emit_the_module()
    {
        // given a host that names the module, so a missing one would be a second error
        var compilation = _Compile(
            "Orders.Api",
            _Group,
            "public static class Host { public static object Module => typeof(Orders.Api.AppModule); }"
        );

        // when
        var driver = GeneratorTestHelper.Run(compilation, out var output, property: "private");

        // then
        var diagnostic = driver.GetRunResult().Diagnostics.Should().ContainSingle().Subject;
        diagnostic.Id.Should().Be("HA007");
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Error);
        diagnostic.GetMessage(CultureInfo.InvariantCulture).Should().Contain("'private'").And.Contain("internal");
        GeneratorTestHelper.Errors(output.GetDiagnostics(AbortToken)).Should().BeEmpty("HA007 must be the only error");
        output.GetTypeByMetadataName("Orders.Api.AppModule")!.DeclaredAccessibility.Should().Be(Accessibility.Public);
    }

    [Fact]
    public void should_report_a_property_value_that_means_nothing_in_a_project_that_declares_nothing()
    {
        var driver = GeneratorTestHelper.Run(
            _Compile("Orders.Api", "public sealed class Order;"),
            out _,
            property: "yes"
        );

        driver.GetRunResult().Diagnostics.Should().ContainSingle().Which.Id.Should().Be("HA007");
        GeneratorTestHelper.HintNames(driver).Should().BeEmpty();
    }

    [Fact]
    public void should_report_a_type_that_has_the_name_of_the_module_and_emit_nothing()
    {
        var compilation = _Compile(
            "Orders.class",
            _Group,
            "namespace Orders.@class { public sealed class AppModule; }"
        );

        var driver = GeneratorTestHelper.Run(compilation, out var output);

        var diagnostic = driver.GetRunResult().Diagnostics.Should().ContainSingle().Subject;
        diagnostic.Id.Should().Be("HA001");
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Error);
        diagnostic
            .GetMessage(CultureInfo.InvariantCulture)
            .Should()
            .Contain("'Orders.@class.AppModule'")
            .And.Contain("GenerateHeadlessAppModule");
        diagnostic.Location.SourceTree!.FilePath.Should().Be("1.cs");
        GeneratorTestHelper.HintNames(driver).Should().BeEmpty();
        GeneratorTestHelper.Errors(output.GetDiagnostics(AbortToken)).Should().BeEmpty("HA001 must be the only error");
    }

    [Theory]
    // With no role class there is no module to clash with.
    [InlineData("Orders.Api", "namespace Orders.Api { public sealed class AppModule; }")]
    // A type of that name elsewhere is another type.
    [InlineData("Orders.Api", "namespace Orders { public sealed class AppModule; }", _Group)]
    public void should_accept_a_type_named_like_the_module_that_does_not_clash(string assembly, params string[] sources)
    {
        var driver = GeneratorTestHelper.Run(_Compile(assembly, sources), out var output);

        driver.GetRunResult().Diagnostics.Should().BeEmpty();
        GeneratorTestHelper.Errors(output.GetDiagnostics(AbortToken)).Should().BeEmpty();
    }

    [Fact]
    public void should_register_every_section_that_found_something_in_the_order_of_the_sections()
    {
        // given
        var compilation = _Compile("Shop.App", _Group, _Plugin, $"namespace Shop {{ {_PluginInterface} }}");

        // when
        var driver = _RunWithPlugins(compilation, out var output);

        // then
        GeneratorTestHelper.Errors(output.GetDiagnostics(AbortToken)).Should().BeEmpty();
        GeneratorTestHelper
            .HintNames(driver)
            .Should()
            .BeEquivalentTo(
                "AppModule.g.cs",
                "AppModule.Endpoints.g.cs",
                "AppModule.Plugins.g.cs",
                "AppModule.Facts.g.cs"
            );
        GeneratorTestHelper
            .Source(driver, "AppModule.g.cs")
            .Should()
            .MatchRegex(@"RegisterEndpoints\(services\);\s+RegisterPlugins\(services\);");
        GeneratorTestHelper
            .Source(driver, "AppModule.Facts.g.cs")
            .Should()
            .Contain("ModuleManifest(1, Module = typeof(global::Shop.App.AppModule))");
        GeneratorTestHelper
            .Facts(driver)
            .Should()
            .Contain(
                """[assembly: global::Headless.Hosting.ModuleFact("plugin", typeof(global::Printer), Identity = "shop.\"printer\"", Related = typeof(int))]"""
            )
            .And.Contain(
                """[assembly: global::Headless.Hosting.ModuleFact("endpoint-group", typeof(global::OrderEndpoints))]"""
            );
    }

    [Fact]
    public void should_leave_out_a_section_that_found_nothing()
    {
        var driver = _RunWithPlugins(_Compile("Shop.App", _Plugin, $"namespace Shop {{ {_PluginInterface} }}"), out _);

        GeneratorTestHelper
            .HintNames(driver)
            .Should()
            .BeEquivalentTo("AppModule.g.cs", "AppModule.Plugins.g.cs", "AppModule.Facts.g.cs");
        GeneratorTestHelper.Source(driver, "AppModule.g.cs").Should().NotContain("RegisterEndpoints");
    }

    [Fact]
    public void should_state_facts_without_a_module_when_no_section_registers_anything()
    {
        // given a section that finds something to state and nothing to register
        var compilation = _Compile("Shop.App", _Plugin, $"namespace Shop {{ {_PluginInterface} }}");

        // when
        var driver = GeneratorTestHelper.Run(
            compilation,
            out var output,
            new AppModuleGenerator([new PluginSection(hasSource: false)])
        );

        // then
        GeneratorTestHelper.Errors(output.GetDiagnostics(AbortToken)).Should().BeEmpty();
        GeneratorTestHelper.HintNames(driver).Should().Equal("AppModule.Facts.g.cs");
        GeneratorTestHelper.Source(driver, "AppModule.Facts.g.cs").Should().Contain("ModuleManifest(1)]");
    }

    [Theory]
    [InlineData("true")]
    [InlineData("internal")]
    [InlineData("private", "HA007")] // a wrong value means a public module, so the facts are the same
    public void should_state_facts_beside_a_type_named_like_the_module_when_no_section_registers_anything(
        string property,
        params string[] expected
    )
    {
        // given
        var compilation = _Compile(
            "Shop.App",
            _Plugin,
            $"namespace Shop {{ {_PluginInterface} }}",
            "namespace Shop.App { public sealed class AppModule; }"
        );

        // when
        var driver = GeneratorTestHelper.Run(
            compilation,
            out var output,
            new AppModuleGenerator([new PluginSection(hasSource: false)]),
            property
        );

        // then
        driver.GetRunResult().Diagnostics.Select(diagnostic => diagnostic.Id).Should().Equal(expected);
        GeneratorTestHelper.Errors(output.GetDiagnostics(AbortToken)).Should().BeEmpty();
        GeneratorTestHelper.HintNames(driver).Should().Equal("AppModule.Facts.g.cs");
    }

    [Theory]
    [InlineData("Generated.Clock clock", "Generated.Clock")]
    [InlineData("int count, System.Func<Generated.Clock[]> clocks", "System.Func<Generated.Clock[]>")]
    public void should_report_a_constructor_dependency_that_does_not_exist_yet(string parameters, string type)
    {
        // given a class whose dependency another source generator writes
        var compilation = _Compile(
            "Shop.App",
            $"public sealed class Printer({parameters}) : Shop.IPlugin<int>;",
            $"namespace Shop {{ {_PluginInterface} }}"
        );

        // when
        var driver = _RunWithPlugins(compilation, out _);

        // then
        var diagnostic = driver.GetRunResult().Diagnostics.Should().ContainSingle().Subject;
        diagnostic.Id.Should().Be("HA002");
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Warning);
        diagnostic.GetMessage(CultureInfo.InvariantCulture).Should().Contain("'Printer'").And.Contain($"'{type}'");
        diagnostic
            .Location.SourceTree!.GetText(AbortToken)
            .ToString(diagnostic.Location.SourceSpan)
            .Should()
            .StartWith(type);
        GeneratorTestHelper.HintNames(driver).Should().Contain("AppModule.Plugins.g.cs");
    }

    [Theory]
    // Nothing constructs an endpoint group or an abstract class.
    [InlineData(
        "public sealed class Orders(Generated.Clock clock) : Headless.Api.IEndpointGroup { public static void Map(Microsoft.AspNetCore.Routing.IEndpointRouteBuilder endpoints) { } }"
    )]
    [InlineData("public abstract class Printer(Generated.Clock clock) : Shop.IPlugin<int>;")]
    [InlineData(_Plugin)]
    public void should_accept_every_other_constructor(string declaration)
    {
        var driver = _RunWithPlugins(
            _Compile("Shop.App", declaration, $"namespace Shop {{ {_PluginInterface} }}"),
            out _
        );

        driver.GetRunResult().Diagnostics.Should().BeEmpty();
    }

    private static CSharpCompilation _Compile(string assembly, params string[] sources) =>
        GeneratorTestHelper.CreateCompilation(
            assembly,
            [.. sources.Select((source, index) => ($"{index}.cs", source))]
        );

    private static GeneratorDriver _RunWithPlugins(CSharpCompilation compilation, out Compilation output) =>
        GeneratorTestHelper.Run(
            compilation,
            out output,
            new AppModuleGenerator([.. AppModuleGenerator.Sections, new PluginSection(hasSource: true)])
        );
}
