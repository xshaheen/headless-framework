// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Immutable;
using Headless.Analyzers;
using Headless.Testing.Tests;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Tests;

public sealed class RawResultEndpointAnalyzerTests : TestBase
{
    // {|text|} marks the span the rule must report; a source without a mark must be silent.
    [Theory]
    [InlineData("app.MapGet(\"/\", () => {|Plain()|});", "Result")]
    [InlineData("app.MapGet(\"/\", () => {|Valued()|});", "Result<Order>")]
    [InlineData("app.MapGet(\"/\", (int id) => {|PlainAsync()|});", "Result")]
    [InlineData("app.MapGet(\"/\", async (int id) => {|await ValuedAsync()|});", "Result<Order>")]
    [InlineData("app.MapGet(\"/\", async (int id) => { await Task.Yield(); return {|Valued()|}; });", "Result<Order>")]
    [InlineData("app.MapGet(\"/\", () => {|ValueTaskAsync()|});", "Result<Order>")]
    [InlineData("app.MapGet(\"/\", () => {|Maybe()|});", "Result")]
    [InlineData("app.MapGet(\"/\", object () => {|Valued()|});", "Result<Order>")]
    [InlineData("app.MapGet(\"/\", {|Result<Order> () => new Order(1)|});", "Result<Order>")]
    [InlineData("app.MapGet(\"/\", delegate (int id) { return {|Plain()|}; });", "Result")]
    [InlineData("app.MapGet(\"/\", {|Plain|});", "Result")]
    [InlineData("app.MapGet(\"/\", {|ValuedAsync|});", "Result<Order>")]
    [InlineData("var handler = () => Plain(); app.MapGet(\"/\", {|handler|});", "Result")]
    [InlineData("app.MapGet(\"/\", (Func<Task<Result>>){|PlainAsync|});", "Result")]
    [InlineData("app.MapPost(\"/\", () => {|Plain()|});", "Result")]
    [InlineData("app.MapPut(\"/\", () => {|Plain()|});", "Result")]
    [InlineData("app.MapPatch(\"/\", () => {|Plain()|});", "Result")]
    [InlineData("app.MapDelete(\"/\", () => {|Plain()|});", "Result")]
    [InlineData("app.Map(\"/\", () => {|Plain()|});", "Result")]
    [InlineData("app.MapMethods(\"/\", [\"GET\"], () => {|Plain()|});", "Result")]
    [InlineData("app.MapFallback(() => {|Plain()|});", "Result")]
    [InlineData("app.MapGroup(\"/orders\").MapGet(\"/\", () => {|Plain()|}).WithName(\"x\");", "Result")]
    // A lambda whose only parameter is the HttpContext becomes a RequestDelegate, which drops what it returns.
    [InlineData("app.MapGet(\"/\", (HttpContext context) => {|PlainAsync()|});", "Result")]
    [InlineData("app.MapGet(\"/\", async (HttpContext context) => {|await ValuedAsync()|});", "Result<Order>")]
    [InlineData("app.MapGet(\"/\", {|FromContextAsync|});", "Result")]
    [InlineData("app.MapFallback(async (HttpContext context) => {|await PlainAsync()|});", "Result")]
    [InlineData("app.MapFallback(\"/{*path}\", {|FromContextAsync|});", "Result")]
    // The delegate returns the value of the assignment.
    [InlineData("app.MapGet(\"/\", () => {|_ = Plain()|});", "Result")]
    [InlineData("app.MapGet(\"/\", () => {|(_ = Plain())|});", "Result")]
    [InlineData("app.MapGet(\"/\", async (int id) => {|_ = await ValuedAsync()|});", "Result<Order>")]
    public async Task should_report_a_handler_that_returns_a_raw_result(string statement, string resultType)
    {
        // given
        var source = _Source(statement);
        var start = source.IndexOf("{|", StringComparison.Ordinal);
        var end = source.IndexOf("|}", StringComparison.Ordinal) - 2;

        // when
        var diagnostics = await _AnalyzeAsync(_Unmark(source));

        // then
        var diagnostic = diagnostics.Should().ContainSingle().Subject;
        diagnostic.Id.Should().Be("HE004");
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Warning);
        diagnostic.GetMessage(CultureInfo.InvariantCulture).Should().Contain($"'{resultType}'");
        // The harness puts its own usings before the source.
        var offset = diagnostic.Location.SourceTree!.Length - _Unmark(source).Length;
        (diagnostic.Location.SourceSpan.Start - offset).Should().Be(start);
        (diagnostic.Location.SourceSpan.End - offset).Should().Be(end);
    }

    [Theory]
    [InlineData("app.MapGet(\"/\", () => Plain().ToHttpResult());")]
    [InlineData("app.MapGet(\"/\", async (int id) => (await ValuedAsync()).ToHttpResult());")]
    [InlineData("app.MapPost(\"/\", () => Valued().ToCreatedHttpResult(order => $\"/{order.Id}\"));")]
    [InlineData("app.MapGet(\"/\", () => Error.Conflict(\"Taken.\").ToHttpResult());")]
    [InlineData(
        "app.MapGet(\"/\", Results<Ok<Order>, ApiErrorHttpResult> () => Error.Conflict(\"x\").ToHttpResult());"
    )]
    [InlineData("app.MapGet(\"/\", () => new Order(1));")]
    // The app's own conversion turns the result into its response type.
    [InlineData("app.MapGet(\"/\", ApiResponse (int id) => Plain());")]
    [InlineData("app.MapGet(\"/\", async Task<ApiResponse> (int id) => await PlainAsync());")]
    [InlineData("app.MapGet(\"/\", () => TypedResults.Ok(new Order(1)));")]
    [InlineData("app.MapGet(\"/\", () => { });")]
    [InlineData("app.MapGet(\"/\", (HttpContext context) => context.Response.WriteAsync(\"x\"));")]
    [InlineData("app.MapGetRequest<GetOrder, Order>(\"/{id}\");")]
    [InlineData("app.MapDeleteRequest<DeleteOrder>(\"/{id}\");")]
    // The delegate returns nothing, so the assignment is a statement: the result is stored or discarded on purpose.
    [InlineData("app.MapGet(\"/\", async (HttpContext context) => _ = await PlainAsync());")]
    [InlineData("app.MapGet(\"/\", async (HttpContext context) => context.Items[\"r\"] = await PlainAsync());")]
    [InlineData("app.MapGet(\"/\", (HttpContext context) => _ = PlainAsync());")]
    [InlineData("app.MapGet(\"/\", (HttpContext context) => (_ = PlainAsync()));")]
    [InlineData("app.MapGet(\"/\", (Action)(() => _ = Plain()));")]
    [InlineData("app.MapGet(\"/\", (Func<Task>)(async () => _ = await PlainAsync()));")]
    [InlineData("app.MapGet(\"/\", (Func<ValueTask>)(async () => _ = await ValuedAsync()));")]
    // The functions inside the handler return to the handler.
    [InlineData(
        "app.MapGet(\"/\", () => { Func<Result> inner = () => { return Plain(); }; return inner().IsSuccess; });"
    )]
    [InlineData("app.MapGet(\"/\", () => { return inner().IsSuccess; Result inner() { return Plain(); } });")]
    // The declared type is all the call shows, and it has no return type.
    [InlineData("Delegate handler = () => Plain(); app.MapGet(\"/\", handler);")]
    // Not an endpoint: another method that takes a delegate, whatever its name.
    [InlineData("Mapper.MapGet(\"/\", () => Plain());")]
    public async Task should_accept_every_other_handler(string statement)
    {
        var diagnostics = await _AnalyzeAsync(_Source(statement));

        diagnostics.Should().BeEmpty();
    }

    [Fact]
    public async Task should_report_each_raw_return_and_not_the_converted_one()
    {
        // given
        const string statement = """
            app.MapGet("/", object (int id) =>
            {
                if (id == 0) { return Plain(); }
                if (id == 1) { return Valued(); }
                return Plain().ToHttpResult();
            });
            """;

        // when
        var diagnostics = await _AnalyzeAsync(_Source(statement));

        // then
        diagnostics.Select(diagnostic => diagnostic.Id).Should().Equal("HE004", "HE004");
    }

    [Fact]
    public async Task should_stay_silent_without_aspnet_core()
    {
        // given - the same handler, mapped by a method of the project itself
        var compilation = CSharpCompilation.Create(
            "NoAspNetCore",
            [
                CSharpSyntaxTree.ParseText(
                    """
                    using System;
                    using Headless.Primitives;

                    Mapper.MapGet("/", () => Result.Success);

                    static class Mapper { public static void MapGet(string pattern, Delegate handler) { } }
                    """,
                    cancellationToken: AbortToken
                ),
            ],
            AnalyzerHarness.References.Where(reference =>
                !reference.Display!.Contains("Microsoft.AspNetCore", StringComparison.Ordinal)
            )
        );
        compilation
            .GetDiagnostics(AbortToken)
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Should()
            .BeEmpty();

        // when
        var diagnostics = await compilation
            .WithAnalyzers([new RawResultEndpointAnalyzer()])
            .GetAllDiagnosticsAsync(AbortToken);

        // then - AD0001 would report a rule that threw
        diagnostics.Select(diagnostic => diagnostic.Id).Should().NotContain(["HE004", "AD0001"]);
    }

    // The ignored-result rule also reports a handler that becomes a RequestDelegate, so these tests read one rule.
    private async Task<ImmutableArray<Diagnostic>> _AnalyzeAsync(string source) =>
        [
            .. (await AnalyzerHarness.AnalyzeAsync(source, AbortToken)).Where(diagnostic =>
                string.Equals(diagnostic.Id, "HE004", StringComparison.Ordinal)
            ),
        ];

    private static string _Unmark(string source) =>
        source.Replace("{|", "", StringComparison.Ordinal).Replace("|}", "", StringComparison.Ordinal);

    private static string _Source(string statement) => $$"""
        using Headless.Api;
        using Headless.Mediator;
        using Microsoft.AspNetCore.Builder;
        using Microsoft.AspNetCore.Http;
        using Microsoft.AspNetCore.Http.HttpResults;
        using Microsoft.AspNetCore.Routing;

        namespace Shop;

        public sealed record Order(int Id);

        public sealed record GetOrder(int Id) : IRequest<Result<Order>>;

        public sealed record DeleteOrder(int Id) : IRequest<Result>;

        public sealed record ApiResponse(bool IsOk)
        {
            public static implicit operator ApiResponse(Result result) => new(result.IsSuccess);
        }

        public static class Mapper
        {
            public static void MapGet(string pattern, Delegate handler) { }
        }

        public static class Endpoints
        {
            public static void Map(IEndpointRouteBuilder app)
            {
                {{statement}}
            }

            private static Result Plain() => Result.Success;

            private static Result? Maybe() => Result.Success;

            private static Result<Order> Valued() => new Order(1);

            private static Task<Result> PlainAsync() => Task.FromResult(Plain());

            private static Task<Result<Order>> ValuedAsync() => Task.FromResult(Valued());

            private static ValueTask<Result<Order>> ValueTaskAsync() => new(Valued());

            private static Task<Result> FromContextAsync(HttpContext context) => PlainAsync();
        }
        """;
}
