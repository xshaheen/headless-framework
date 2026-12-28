// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Immutable;
using Headless.Analyzers;
using Headless.Testing.Tests;
using Microsoft.CodeAnalysis;

namespace Tests;

public sealed class DirectEndpointGroupMapAnalyzerTests : TestBase
{
    [Theory]
    [InlineData("Orders.Map(app);", "Orders.Map(app)", "'Orders'")]
    [InlineData("Orders.Map(app.MapGroup(\"/v1\"));", "Orders.Map(app.MapGroup(\"/v1\"))", "'Orders'")]
    [InlineData("ConcreteBase.Map(app);", "ConcreteBase.Map(app)", "'ConcreteBase'")]
    [InlineData("Action<IEndpointRouteBuilder> map = Orders.Map; map(app);", "Orders.Map", "'Orders'")]
    // C# binds these to the base type, and the call still maps the group that it names.
    [InlineData("Derived.Map(app);", "Derived.Map(app)", "'Derived'")]
    [InlineData("Action<IEndpointRouteBuilder> map = Derived.Map; map(app);", "Derived.Map", "'Derived'")]
    [InlineData("Borrower.Map(app);", "Borrower.Map(app)", "'Borrower'")]
    // Outside a derived group, the base puts the endpoints of that group under another policy.
    [InlineData("CrudBase.Map(app);", "CrudBase.Map(app)", "'CrudBase'")]
    [InlineData("Crud<int>.Map(app);", "Crud<int>.Map(app)", "'Crud<int>'")]
    [InlineData("MapAll<Orders>(app);", "TGroup.Map(app)", "'TGroup'")]
    public async Task should_report_a_direct_call(string statement, string reported, string group)
    {
        // given
        var helper = statement.StartsWith("MapAll", StringComparison.Ordinal)
            ? "private static void MapAll<TGroup>(IEndpointRouteBuilder app) where TGroup : IEndpointGroup => TGroup.Map(app);"
            : "";

        // when
        var diagnostics = await _AnalyzeAsync(statement, helper);

        // then
        var diagnostic = diagnostics.Should().ContainSingle().Subject;
        diagnostic.Id.Should().Be("HE006");
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Error);
        diagnostic.GetMessage(CultureInfo.InvariantCulture).Should().Contain(group).And.Contain("MapEndpoints<");
        diagnostic
            .Location.SourceTree!.GetText(AbortToken)
            .ToString(diagnostic.Location.SourceSpan)
            .Should()
            .Be(reported);
    }

    [Theory]
    [InlineData("app.MapEndpoints<Orders>();")]
    // Other methods of the same name.
    [InlineData("Orders.Map(1);")]
    [InlineData("Mapper.Map(app);")]
    [InlineData("app.Map(\"/x\", () => 1);")]
    [InlineData("_ = nameof(Orders.Map);")]
    public async Task should_accept_every_other_call(string statement)
    {
        (await _AnalyzeAsync(statement, "")).Should().BeEmpty();
    }

    [Theory]
    [InlineData("Returns", "CrudBase", "CrudBase.Map(endpoints);")]
    [InlineData("Returns", "Crud<int>", "Crud<int>.Map(endpoints);")]
    [InlineData("Returns<T>", "Crud<T>", "Crud<T>.Map(endpoints);")]
    [InlineData("Returns", "CrudBase", "endpoints.MapGet(\"/x\", () => { CrudBase.Map(endpoints); });")]
    public async Task should_accept_a_group_that_calls_the_map_method_of_its_own_base(
        string name,
        string baseType,
        string call
    )
    {
        // given
        var group =
            $"public sealed class {name} : {baseType}, IEndpointGroup {{ public static new void Map(IEndpointRouteBuilder endpoints) {{ {call} }} }}";

        // when
        var diagnostics = await _AnalyzeAsync("", "", group);

        // then
        diagnostics.Should().BeEmpty();
    }

    [Fact]
    public async Task should_report_a_group_that_calls_its_base_with_the_type_arguments_of_another_group()
    {
        // given
        const string groups = """
            public sealed class Invoices : Crud<string>;

            public sealed class Returns : Crud<int>, IEndpointGroup
            {
                public static new void Map(IEndpointRouteBuilder endpoints) { Crud<string>.Map(endpoints); }
            }
            """;

        // when
        var diagnostics = await _AnalyzeAsync("", "", groups);

        // then
        var diagnostic = diagnostics.Should().ContainSingle().Subject;
        diagnostic.Id.Should().Be("HE006");
        diagnostic.GetMessage(CultureInfo.InvariantCulture).Should().Contain("'Crud<string>'");
    }

    private Task<ImmutableArray<Diagnostic>> _AnalyzeAsync(string statement, string helper, string types = "") =>
        MinimalApiHarness.AnalyzeAsync(
            new DirectEndpointGroupMapAnalyzer(),
            $$"""
            using System;
            using Headless.Api;
            using Microsoft.AspNetCore.Builder;
            using Microsoft.AspNetCore.Routing;

            public sealed class Orders : IEndpointGroup
            {
                public static void Map(IEndpointRouteBuilder endpoints) { }
                public static void Map(int version) { }
            }

            public class ConcreteBase : IEndpointGroup
            {
                public static void Map(IEndpointRouteBuilder endpoints) { }
            }

            public abstract class CrudBase : IEndpointGroup
            {
                public static void Map(IEndpointRouteBuilder endpoints) { }
            }

            public class Crud<T> : IEndpointGroup
            {
                public static void Map(IEndpointRouteBuilder endpoints) { }
            }

            public sealed class Derived : CrudBase;

            public class Helpers
            {
                public static void Map(IEndpointRouteBuilder endpoints) { }
            }

            public sealed class Borrower : Helpers, IEndpointGroup;

            {{types}}

            public static class Mapper
            {
                public static void Map(IEndpointRouteBuilder endpoints) { }
            }

            public static class Caller
            {
                public static void Run(IEndpointRouteBuilder app)
                {
                    {{statement}}
                }

                {{helper}}
            }
            """,
            AbortToken
        );
}
