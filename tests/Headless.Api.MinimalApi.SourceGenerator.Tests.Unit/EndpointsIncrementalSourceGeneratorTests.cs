// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.RegularExpressions;
using Headless.Testing.Tests;
using Microsoft.CodeAnalysis;

namespace Tests;

public sealed partial class EndpointsIncrementalSourceGeneratorTests : TestBase
{
    private const string _Map = "public static void Map(IEndpointRouteBuilder endpoints) { }";

    // A second, valid group in the sources that report an error, to prove the error does not stop the others.
    private const string _ValidGroup = $"public sealed class ValidEndpoints : IEndpointGroup {{ {_Map} }}";

    [Theory]
    [InlineData("public sealed class Orders : IEndpointGroup { @Map }", "Orders")]
    [InlineData("internal sealed class Orders : IEndpointGroup { @Map }", "Orders")]
    [InlineData("public sealed record Orders : IEndpointGroup { @Map }", "Orders")]
    [InlineData("public struct Orders : IEndpointGroup { @Map }", "Orders")]
    [InlineData("public record struct Orders : IEndpointGroup { @Map }", "Orders")]
    [InlineData("public ref struct Orders : IEndpointGroup { @Map }", "Orders")]
    [InlineData(
        "internal static class Feature { internal sealed class Orders : IEndpointGroup { @Map } }",
        "Feature.Orders"
    )]
    [InlineData("public sealed class Orders : Headless.Api.IEndpointGroup { @Map }", "Orders")]
    [InlineData("public sealed class Orders : global::Headless.Api.IEndpointGroup { @Map }", "Orders")]
    [InlineData(
        "public sealed class Orders : System.IDisposable, IEndpointGroup { @Map public void Dispose() { } }",
        "Orders"
    )]
    [InlineData(
        "public sealed class Orders : IEndpointGroup { static void IEndpointGroup.Map(IEndpointRouteBuilder endpoints) { } }",
        "Orders"
    )]
    [InlineData("public sealed class @event : IEndpointGroup { @Map }", "@event")]
    public void should_map_every_type_shape_that_can_implement_a_group(string declaration, string typeName)
    {
        // when
        var driver = _Run(declaration, out var compilation);

        // then
        _Errors(compilation).Should().BeEmpty();
        _MappedTypes(driver).Should().Equal($"global::Shop.{typeName}");
    }

    [Fact]
    public void should_map_a_group_that_names_the_interface_through_a_namespace_alias()
    {
        var driver = GeneratorTestHelper.Run(
            $$"""
            using Microsoft.AspNetCore.Routing;
            using Api = Headless.Api;

            namespace Shop;

            public sealed class Orders : Api::IEndpointGroup { {{_Map}} }
            """,
            out var compilation
        );

        _Errors(compilation).Should().BeEmpty();
        _MappedTypes(driver).Should().Equal("global::Shop.Orders");
    }

    [Fact]
    public void should_map_a_partial_group_once_when_several_parts_name_the_interface()
    {
        var driver = _Run(
            $"public sealed partial class Orders : IEndpointGroup {{ {_Map} }} public partial class Orders : IEndpointGroup {{ }}",
            out var compilation
        );

        _Errors(compilation).Should().BeEmpty();
        _MappedTypes(driver).Should().Equal("global::Shop.Orders");
    }

    [Theory]
    [InlineData("[System.Obsolete] public sealed class Orders : IEndpointGroup { @Map }", "Orders")]
    [InlineData("[System.Obsolete(\"Use V2\")] public sealed class Orders : IEndpointGroup { @Map }", "Orders")]
    [InlineData(
        "[System.Obsolete] public static class V1 { public sealed class Orders : IEndpointGroup { @Map } }",
        "V1.Orders"
    )]
    public void should_map_an_obsolete_group_without_a_warning(string declaration, string typeName)
    {
        var driver = _Run(declaration, out var compilation);

        compilation.Where(diagnostic => diagnostic.Id is "CS0612" or "CS0618").Should().BeEmpty();
        _MappedTypes(driver).Should().Equal($"global::Shop.{typeName}");
    }

    [Theory]
    [InlineData("public abstract class Base : IEndpointGroup { @Map } public sealed class Orders : Base;")]
    [InlineData("public interface IBase : IEndpointGroup; public sealed class Orders : IBase { @Map }")]
    public void should_report_only_the_base_when_a_group_inherits_the_interface(string declaration)
    {
        var driver = _Run(declaration, out _);

        driver.GetRunResult().Diagnostics.Should().ContainSingle().Which.Id.Should().Be("HE001");
        driver.GetRunResult().GeneratedTrees.Should().BeEmpty();
    }

    [Fact]
    public void should_map_only_the_groups_of_its_own_assembly()
    {
        // given
        GeneratorTestHelper.Run(
            GeneratorTestHelper.CreateCompilation("Library", [("library.cs", _Source(_ValidGroup))]),
            out var library
        );
        var host = GeneratorTestHelper.CreateCompilation(
            "Host",
            [
                (
                    "host.cs",
                    _Source(
                        "public sealed class HostEndpoints : IEndpointGroup { public static void Map(IEndpointRouteBuilder endpoints) => endpoints.MapEndpoints<Library.EndpointsModule>(); }"
                    )
                ),
            ]
        );

        // when
        var driver = GeneratorTestHelper.Run(host.AddReferences(library.ToMetadataReference()), out var compiled);

        // then
        _Errors(compiled.GetDiagnostics(AbortToken)).Should().BeEmpty();
        _MappedTypes(driver).Should().Equal("global::Shop.HostEndpoints");
    }

    [Theory]
    [InlineData("")]
    [InlineData("public sealed class Orders : System.IDisposable { public void Dispose() { } }")]
    [InlineData("public sealed class Orders { @Map }")]
    public void should_emit_nothing_when_the_assembly_has_no_groups(string declaration)
    {
        var driver = _Run(declaration, out var compilation);

        _Errors(compilation).Should().BeEmpty();
        driver.GetRunResult().GeneratedTrees.Should().BeEmpty();
    }

    [Fact]
    public void should_ignore_an_interface_with_the_same_name_from_another_namespace()
    {
        var driver = GeneratorTestHelper.Run(
            """
            namespace Shop;

            public interface IEndpointGroup;

            public sealed class Orders : IEndpointGroup;
            """,
            out var compilation
        );

        _Errors(compilation).Should().BeEmpty();
        driver.GetRunResult().GeneratedTrees.Should().BeEmpty();
    }

    [Theory]
    [InlineData("Orders-Api", "Orders_Api")]
    [InlineData("2024.Orders", "_2024.Orders")]
    [InlineData("Orders.class", "Orders.@class")]
    public void should_place_the_module_in_a_valid_namespace_named_after_the_assembly(
        string assemblyName,
        string expectedNamespace
    )
    {
        var driver = GeneratorTestHelper.Run(_Source(_ValidGroup), out var compilation, assemblyName);

        _Errors(compilation).Should().BeEmpty();
        _GeneratedSource(driver).Should().Contain($"namespace {expectedNamespace}\n");
    }

    [Theory]
    [InlineData("HE001", "public abstract class Orders : IEndpointGroup { @Map }", "Shop.Orders")]
    [InlineData("HE001", "public interface IOrders : IEndpointGroup;", "Shop.IOrders")]
    [InlineData("HE002", "public sealed class Orders<T> : IEndpointGroup { @Map }", "Shop.Orders<T>")]
    [InlineData(
        "HE002",
        "public static class Feature<T> { public sealed class Orders : IEndpointGroup { @Map } }",
        "Shop.Feature<T>.Orders"
    )]
    [InlineData(
        "HE003",
        "public static class Feature { private sealed class Orders : IEndpointGroup { @Map } }",
        "Shop.Feature.Orders"
    )]
    [InlineData(
        "HE003",
        "public class Feature { protected sealed class Orders : IEndpointGroup { @Map } }",
        "Shop.Feature.Orders"
    )]
    [InlineData(
        "HE003",
        "file static class Feature { public sealed class Orders : IEndpointGroup { @Map } }",
        "Shop.Feature.Orders"
    )]
    [InlineData("HE003", "file sealed class Orders : IEndpointGroup { @Map }", "Shop.Orders")]
    public void should_report_a_group_it_cannot_map_and_still_map_the_rest(
        string id,
        string declaration,
        string typeName
    )
    {
        // when
        var driver = _Run(declaration + "\n" + _ValidGroup, out var compilation);

        // then
        var diagnostic = driver.GetRunResult().Diagnostics.Should().ContainSingle().Subject;
        diagnostic.Id.Should().Be(id);
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Error);
        diagnostic.GetMessage(CultureInfo.InvariantCulture).Should().Contain($"'{typeName}'");
        _TextAt(diagnostic.Location).Should().BeOneOf("Orders", "IOrders");

        _Errors(compilation).Should().BeEmpty("the generated module must not reference the type it reported");
        _MappedTypes(driver).Should().Equal("global::Shop.ValidEndpoints");
    }

    [Fact]
    public void should_report_a_partial_group_once_when_several_parts_name_the_interface()
    {
        var driver = _Run(
            $"public abstract partial class Orders : IEndpointGroup {{ {_Map} }} public partial class Orders : IEndpointGroup {{ }}",
            out _
        );

        driver.GetRunResult().Diagnostics.Should().ContainSingle().Which.Id.Should().Be("HE001");
        driver.GetRunResult().GeneratedTrees.Should().BeEmpty();
    }

    [Fact]
    public void should_report_a_file_local_group_that_shares_its_name_with_one_that_maps()
    {
        // given
        var compilation = GeneratorTestHelper.CreateCompilation(
            "Orders.Api",
            [
                ("public.cs", _Source(_ValidGroup)),
                ("local.cs", _Source($"file sealed class ValidEndpoints : IEndpointGroup {{ {_Map} }}")),
            ]
        );

        // when
        var driver = GeneratorTestHelper.Run(compilation);

        // then
        driver.GetRunResult().Diagnostics.Should().ContainSingle().Which.Id.Should().Be("HE003");
        _MappedTypes(driver).Should().Equal("global::Shop.ValidEndpoints");
    }

    private static GeneratorDriver _Run(string declaration, out ImmutableArray<Diagnostic> compilationDiagnostics) =>
        GeneratorTestHelper.Run(
            _Source(declaration.Replace("@Map", _Map, StringComparison.Ordinal)),
            out compilationDiagnostics
        );

    private static string _Source(string declaration) => $"""
        using Headless.Api;
        using Microsoft.AspNetCore.Routing;

        namespace Shop;

        {declaration}
        """;

    private static IEnumerable<Diagnostic> _Errors(ImmutableArray<Diagnostic> diagnostics) =>
        diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);

    private static string _GeneratedSource(GeneratorDriver driver) =>
        driver.GetRunResult().GeneratedTrees.Should().ContainSingle().Subject.ToString();

    private static IEnumerable<string> _MappedTypes(GeneratorDriver driver) =>
        _MapCallRegex.Matches(_GeneratedSource(driver)).Select(match => match.Groups["type"].Value);

    private static string _TextAt(Location location) => location.SourceTree!.GetText().ToString(location.SourceSpan);

    [GeneratedRegex(
        @"MapEndpoints<(?<type>[^>]+)>\(endpoints\)",
        RegexOptions.ExplicitCapture,
        matchTimeoutMilliseconds: 1000
    )]
    private static partial Regex _MapCallRegex { get; }
}
