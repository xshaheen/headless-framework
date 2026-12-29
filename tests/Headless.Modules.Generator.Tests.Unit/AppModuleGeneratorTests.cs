// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Generators;
using Headless.Modules.Generator;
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

    [Fact]
    public void should_emit_and_report_nothing_when_the_project_declares_no_module()
    {
        // given a mappable group, one that a rule reports, and a class that only has a module's name
        var compilation = _CompileWithoutModule(
            "Orders.Api",
            _Group,
            "file sealed class Local : Headless.Api.IEndpointGroup { public static void Map(Microsoft.AspNetCore.Routing.IEndpointRouteBuilder endpoints) { } }",
            "namespace Orders.Api { public sealed class AppModule; }"
        );

        // when
        var driver = GeneratorTestHelper.Run(compilation, out var output);

        // then
        GeneratorTestHelper.HintNames(driver).Should().BeEmpty();
        driver.GetRunResult().Diagnostics.Should().BeEmpty();
        GeneratorTestHelper.Errors(output.GetDiagnostics(AbortToken)).Should().BeEmpty();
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
    [InlineData("public", Accessibility.Public)]
    [InlineData("internal", Accessibility.Internal)]
    [InlineData("", Accessibility.Internal)]
    public void should_complete_the_class_the_project_declares(string modifier, Accessibility expected)
    {
        // given a module of the project's own name, outside the namespace of the assembly
        var compilation = _CompileWithoutModule(
            "Orders.Api",
            _Group,
            $"namespace Shop.Orders.Registration; {modifier} sealed partial class OrdersModule : Headless.Hosting.IModule;"
        );

        // when
        var driver = GeneratorTestHelper.Run(compilation, out var output);

        // then
        driver.GetRunResult().Diagnostics.Should().BeEmpty();
        GeneratorTestHelper.Errors(output.GetDiagnostics(AbortToken)).Should().BeEmpty();
        GeneratorTestHelper
            .HintNames(driver)
            .Should()
            .BeEquivalentTo("OrdersModule.g.cs", "OrdersModule.Endpoints.g.cs", "OrdersModule.Facts.g.cs");
        GeneratorTestHelper
            .Source(driver, "OrdersModule.Facts.g.cs")
            .Should()
            .Contain("ModuleManifest(1, Module = typeof(global::Shop.Orders.Registration.OrdersModule))");
        output
            .GetTypeByMetadataName("Shop.Orders.Registration.OrdersModule")!
            .DeclaredAccessibility.Should()
            .Be(expected);
        output.GetTypeByMetadataName("Orders.Api.AppModule").Should().BeNull();
    }

    [Theory]
    [InlineData("public sealed partial class OrdersModule : Headless.Hosting.IModule;")]
    // An interface of the project that extends the contract declares a module too.
    [InlineData(
        "public interface IShopModule : Headless.Hosting.IModule; public partial class OrdersModule : IShopModule;"
    )]
    // The parts of one class are one module.
    [InlineData(
        "public partial class OrdersModule : Headless.Hosting.IModule; public partial class OrdersModule : Headless.Hosting.IModule;"
    )]
    public void should_complete_a_module_in_the_global_namespace(string declaration)
    {
        var driver = GeneratorTestHelper.Run(_CompileWithoutModule("Orders.Api", _Group, declaration), out var output);

        driver.GetRunResult().Diagnostics.Should().BeEmpty();
        GeneratorTestHelper.Errors(output.GetDiagnostics(AbortToken)).Should().BeEmpty();
        GeneratorTestHelper
            .HintNames(driver)
            .Should()
            .BeEquivalentTo("OrdersModule.g.cs", "OrdersModule.Endpoints.g.cs", "OrdersModule.Facts.g.cs");
        GeneratorTestHelper.Source(driver, "OrdersModule.g.cs").Should().NotContain("namespace");
    }

    [Fact]
    public void should_complete_a_module_that_has_nothing_to_register_yet()
    {
        var driver = GeneratorTestHelper.Run(_Compile("Orders.Api", "public sealed class Order;"), out var output);

        driver.GetRunResult().Diagnostics.Should().BeEmpty();
        GeneratorTestHelper.Errors(output.GetDiagnostics(AbortToken)).Should().BeEmpty();
        GeneratorTestHelper.HintNames(driver).Should().Equal("AppModule.g.cs");
        GeneratorTestHelper.Source(driver, "AppModule.g.cs").Should().NotContain("Register(services)");
    }

    [Theory]
    [InlineData("public sealed class Broken : Headless.Hosting.IModule;", "it is not partial")]
    [InlineData("public abstract partial class Broken : Headless.Hosting.IModule;", "it is abstract")]
    [InlineData("public static partial class Broken : Headless.Hosting.IModule;", "it is static")]
    [InlineData("public sealed partial class Broken<T> : Headless.Hosting.IModule;", "it is generic")]
    [InlineData("file sealed partial class Broken : Headless.Hosting.IModule;", "it is file-local")]
    [InlineData(
        "public static class Outer { public sealed partial class Broken : Headless.Hosting.IModule; }",
        "it is nested in another type"
    )]
    [InlineData(
        "public static class Outer { private sealed partial class Broken : Headless.Hosting.IModule; }",
        "it is nested in another type"
    )]
    [InlineData("public partial record Broken : Headless.Hosting.IModule;", "it is a record, not a class")]
    [InlineData("public partial struct Broken : Headless.Hosting.IModule;", "it is not a class")]
    [InlineData(
        "public sealed partial class Broken : Headless.Hosting.IModule { static void Headless.Hosting.IModule.Register(Microsoft.Extensions.DependencyInjection.IServiceCollection services) { } }",
        "it declares a 'Register' method of its own"
    )]
    [InlineData(
        "public sealed partial class Broken : Headless.Hosting.IModule { public static void Register(Microsoft.Extensions.DependencyInjection.IServiceCollection services) { } }",
        "it declares a 'Register' method of its own"
    )]
    public void should_report_a_module_it_cannot_complete_and_register_nothing(string declaration, string reason)
    {
        // given
        var compilation = _CompileWithoutModule("Orders.Api", _Group, declaration);

        // when
        var driver = GeneratorTestHelper.Run(compilation, out _);

        // then
        var diagnostic = driver.GetRunResult().Diagnostics.Should().ContainSingle().Subject;
        diagnostic.Id.Should().Be("HA009");
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Error);
        diagnostic.GetMessage(CultureInfo.InvariantCulture).Should().Contain("Broken").And.Contain(reason);
        diagnostic.Location.SourceTree!.FilePath.Should().Be("1.cs");
        GeneratorTestHelper.HintNames(driver).Should().BeEmpty();
    }

    [Theory]
    [InlineData(
        "public sealed class ManualModule : Headless.Hosting.IModule { static void Headless.Hosting.IModule.Register(Microsoft.Extensions.DependencyInjection.IServiceCollection services) { } }"
    )]
    [InlineData(
        "public sealed class ManualModule : Headless.Hosting.IModule { public static void Register(Microsoft.Extensions.DependencyInjection.IServiceCollection services) { } }"
    )]
    [InlineData(
        "public static class Outer { private sealed class FakeModule : Headless.Hosting.IModule { static void Headless.Hosting.IModule.Register(Microsoft.Extensions.DependencyInjection.IServiceCollection services) { } } }"
    )]
    public void should_ignore_a_hand_written_non_partial_module(string declaration)
    {
        var driver = GeneratorTestHelper.Run(_CompileWithoutModule("Orders.Api", _Group, declaration), out var output);

        driver.GetRunResult().Diagnostics.Should().BeEmpty();
        GeneratorTestHelper.Errors(output.GetDiagnostics(AbortToken)).Should().BeEmpty();
        GeneratorTestHelper.HintNames(driver).Should().BeEmpty();
    }

    [Fact]
    public void should_generate_a_partial_module_alongside_a_hand_written_non_partial_module()
    {
        var compilation = _CompileWithoutModule(
            "Orders.Api",
            _Group,
            "namespace Shop; public sealed partial class OrdersModule : Headless.Hosting.IModule;",
            "namespace Shop; public static class Tests { private sealed class FakeModule : Headless.Hosting.IModule { static void Headless.Hosting.IModule.Register(Microsoft.Extensions.DependencyInjection.IServiceCollection services) { } } }"
        );

        var driver = GeneratorTestHelper.Run(compilation, out var output);

        driver.GetRunResult().Diagnostics.Should().BeEmpty();
        GeneratorTestHelper.Errors(output.GetDiagnostics(AbortToken)).Should().BeEmpty();
        GeneratorTestHelper
            .HintNames(driver)
            .Should()
            .BeEquivalentTo("OrdersModule.g.cs", "OrdersModule.Endpoints.g.cs", "OrdersModule.Facts.g.cs");
    }

    [Fact]
    public void should_register_into_the_first_of_two_modules_and_report_the_second()
    {
        // given two modules, declared in the order their names do not sort in
        var compilation = _CompileWithoutModule(
            "Orders.Api",
            _Group,
            "namespace Shop; public sealed partial class SecondModule : Headless.Hosting.IModule;",
            "namespace Shop; public sealed partial class FirstModule : Headless.Hosting.IModule;"
        );

        // when
        var driver = GeneratorTestHelper.Run(compilation, out var output);

        // then
        var diagnostic = driver.GetRunResult().Diagnostics.Should().ContainSingle().Subject;
        diagnostic.Id.Should().Be("HA010");
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Error);
        diagnostic
            .GetMessage(CultureInfo.InvariantCulture)
            .Should()
            .Contain("Shop.SecondModule")
            .And.Contain("Shop.FirstModule");
        diagnostic.Location.SourceTree!.FilePath.Should().Be("1.cs");
        GeneratorTestHelper.Errors(output.GetDiagnostics(AbortToken)).Should().BeEmpty("HA010 must be the only error");
        GeneratorTestHelper
            .HintNames(driver)
            .Should()
            .BeEquivalentTo("FirstModule.g.cs", "FirstModule.Endpoints.g.cs", "FirstModule.Facts.g.cs");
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
    public void should_state_facts_that_name_no_module_when_no_section_registers_anything()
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
        GeneratorTestHelper.HintNames(driver).Should().BeEquivalentTo("AppModule.g.cs", "AppModule.Facts.g.cs");
        GeneratorTestHelper.Source(driver, "AppModule.Facts.g.cs").Should().Contain("ModuleManifest(1)]");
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

    private static CSharpCompilation _CompileWithoutModule(string assembly, params string[] sources) =>
        GeneratorTestHelper.CreateCompilation(
            assembly,
            [.. sources.Select((source, index) => ($"{index}.cs", source))],
            module: ""
        );

    private static GeneratorDriver _RunWithPlugins(CSharpCompilation compilation, out Compilation output) =>
        GeneratorTestHelper.Run(
            compilation,
            out output,
            new AppModuleGenerator([.. AppModuleGenerator.Sections, new PluginSection(hasSource: true)])
        );
}
