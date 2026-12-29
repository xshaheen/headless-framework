// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Immutable;
using Headless.Analyzers;
using Headless.Testing.Tests;
using Microsoft.CodeAnalysis;

namespace Tests;

public sealed class MiddlewareOrderAnalyzerTests : TestBase
{
    [Theory]
    [InlineData("UseHeadlessTenancy()", "UseAuthentication()", "no request gets the tenant of its user")]
    [InlineData("UseResponseCaching()", "UseCors(\"spa\")", "has no CORS headers")]
    [InlineData("UseOutputCache()", "UseCors(policy => policy.AllowAnyOrigin())", "has no CORS headers")]
    [InlineData("UseHeadlessHttpIdempotency()", "UseResponseCompression()", "the first request accepted")]
    public async Task should_name_both_calls_and_the_one_to_move(string early, string first, string consequence)
    {
        // when
        var wrong = await _AnalyzeAsync($"app.{early}; app.{first};");
        var right = await _AnalyzeAsync($"app.{first}; app.{early};");

        // then
        var mistake = $"'{early[..early.IndexOf('(', StringComparison.Ordinal)]}()'";
        var other = $"'{first[..first.IndexOf('(', StringComparison.Ordinal)]}()'";
        var diagnostic = wrong.Should().ContainSingle().Subject;
        diagnostic.Id.Should().Be("HE008");
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Warning);
        diagnostic
            .GetMessage(CultureInfo.InvariantCulture)
            .Should()
            .StartWith($"{mistake} runs before {other}, so ")
            .And.Contain(consequence)
            .And.EndWith($"; move {mistake} below {other}");
        _TextAt(diagnostic).Should().Be($"app.{early}");
        right.Should().BeEmpty();
    }

    [Theory]
    [InlineData("app.UseHeadlessTenancy().UseAuthentication();", "app.UseHeadlessTenancy()")]
    [InlineData(
        "app.UseRouting().UseHeadlessTenancy().UseRouting().UseAuthentication();",
        "app.UseRouting().UseHeadlessTenancy()"
    )]
    [InlineData(
        "((IApplicationBuilder)app).UseHeadlessTenancy(); app.UseAuthentication();",
        "((IApplicationBuilder)app).UseHeadlessTenancy()"
    )]
    [InlineData(
        "SetupApiTenancy.UseHeadlessTenancy(app); app.UseAuthentication();",
        "SetupApiTenancy.UseHeadlessTenancy(app)"
    )]
    [InlineData("app.UseHeadlessTenancy(); if (flag) { app.UseAuthentication(); }", "app.UseHeadlessTenancy()")]
    [InlineData("if (flag) { app.UseHeadlessTenancy(); app.UseAuthentication(); }", "app.UseHeadlessTenancy()")]
    [InlineData(
        "app.Map(\"/x\", branch => { branch.UseHeadlessTenancy(); branch.UseAuthentication(); });",
        "branch.UseHeadlessTenancy()"
    )]
    [InlineData(
        "void Configure() { app.UseHeadlessTenancy(); app.UseAuthentication(); } Configure();",
        "app.UseHeadlessTenancy()"
    )]
    [InlineData(
        "switch (flag) { case true: app.UseHeadlessTenancy(); app.UseAuthentication(); break; }",
        "app.UseHeadlessTenancy()"
    )]
    // Another pipeline has the first one already, and no request of this one goes through it.
    [InlineData(
        "app.Map(\"/x\", branch => branch.UseAuthentication()); app.UseHeadlessTenancy(); app.UseAuthentication();",
        "app.UseHeadlessTenancy()"
    )]
    [InlineData(
        "other.UseAuthentication(); app.UseHeadlessTenancy(); app.UseAuthentication();",
        "app.UseHeadlessTenancy()"
    )]
    [InlineData(
        "app.UseAuthentication(); app = other; app.UseHeadlessTenancy(); app.UseAuthentication();",
        "app.UseHeadlessTenancy()"
    )]
    // The variable keeps its builder, or gets another one only after the call.
    [InlineData("builder.UseHeadlessTenancy(); builder = builder.UseAuthentication();", "builder.UseHeadlessTenancy()")]
    [InlineData(
        "builder.UseHeadlessTenancy(); builder = builder.UseRouting(); builder.UseAuthentication();",
        "builder.UseHeadlessTenancy()"
    )]
    // No request that enters a branch passes the calls of the other one.
    [InlineData(
        "if (flag) { app.UseAuthentication(); } else { app.UseHeadlessTenancy(); app.UseAuthentication(); }",
        "app.UseHeadlessTenancy()"
    )]
    [InlineData(
        "switch (flag) { case true: app.UseAuthentication(); break; default: app.UseHeadlessTenancy(); app.UseAuthentication(); break; }",
        "app.UseHeadlessTenancy()"
    )]
    [InlineData(
        "_ = flag switch { true => app.UseAuthentication(), _ => app.UseHeadlessTenancy().UseAuthentication() };",
        "app.UseHeadlessTenancy()"
    )]
    [InlineData(
        "if (flag) { app.UseAuthentication(); } else { app.Map(\"/x\", branch => { branch.UseHeadlessTenancy(); branch.UseAuthentication(); }); }",
        "branch.UseHeadlessTenancy()"
    )]
    public async Task should_compare_the_calls_of_one_pipeline(string statements, string reported)
    {
        var diagnostics = await _AnalyzeAsync(statements);

        _TextAt(diagnostics.Should().ContainSingle().Subject).Should().Be(reported);
    }

    [Theory]
    [InlineData("app.UseHeadlessTenancy(); app.UseAuthentication();", 1)]
    [InlineData("app.UseAuthentication(); app.UseHeadlessTenancy();", 0)]
    public async Task should_compare_the_top_level_statements_of_a_program(string statements, int reports)
    {
        var diagnostics = await MinimalApiHarness.AnalyzeAsync(
            new MiddlewareOrderAnalyzer(),
            $$"""
            using Headless.Api;
            using Microsoft.AspNetCore.Builder;

            var builder = WebApplication.CreateBuilder(args);
            var app = builder.Build();
            {{statements}}
            app.Run();
            """,
            AbortToken,
            OutputKind.ConsoleApplication
        );

        diagnostics.Select(diagnostic => diagnostic.Id).Should().Equal(Enumerable.Repeat("HE008", reports));
    }

    [Fact]
    public async Task should_report_a_call_once_when_two_calls_should_come_first()
    {
        var diagnostics = await _AnalyzeAsync("app.UseOutputCache(); app.UseCors(\"first\"); app.UseCors(\"second\");");

        _TextAt(diagnostics.Should().ContainSingle().Subject).Should().Be("app.UseOutputCache()");
    }

    [Theory]
    // The standard order.
    [InlineData(
        "app.UseResponseCompression(); app.UseRouting(); app.UseCors(\"spa\"); app.UseResponseCaching(); app.UseOutputCache(); app.UseHeadlessTenantCatalogResolution(); app.UseAuthentication(); app.UseHeadlessTenancy(); app.UseAuthorization(); app.UseHeadlessHttpIdempotency();"
    )]
    // Each endpoint names its CORS policy, and no cached endpoint has to have one.
    [InlineData("app.UseOutputCache(); app.UseCors();")]
    // A policy that names its authentication schemes signs the caller in itself.
    [InlineData("app.UseAuthorization(); app.UseAuthentication();")]
    // The key of an anonymous webhook comes from its headers.
    [InlineData("app.UseHeadlessHttpIdempotency(); app.UseAuthentication(); app.UseAuthorization();")]
    // Authorization that asks for a role needs no tenant, and a token that is the same for every tenant needs none either.
    [InlineData("app.UseAuthentication(); app.UseAuthorization(); app.UseHeadlessTenancy();")]
    [InlineData("app.UseAuthentication(); app.UseHeadlessTenantCatalogResolution(); app.UseAuthorization();")]
    // The scope of a key is the user, and never the current tenant.
    [InlineData(
        "app.UseAuthentication(); app.UseAuthorization(); app.UseHeadlessHttpIdempotency(); app.UseHeadlessTenancy();"
    )]
    // Another pipeline.
    [InlineData("app.Map(\"/x\", branch => branch.UseHeadlessTenancy()); app.UseAuthentication();")]
    [InlineData("app.UseHeadlessTenancy(); app.UseWhen(context => true, branch => branch.UseAuthentication());")]
    [InlineData("app.UseHeadlessTenancy(); other.UseAuthentication();")]
    [InlineData("((IApplicationBuilder)app).New().UseHeadlessTenancy(); app.UseAuthentication();")]
    [InlineData("app.UseHeadlessTenancy(); app = other; app.UseAuthentication();")]
    [InlineData("app.UseAuthentication(); app = other; app.UseHeadlessTenancy();")]
    // Branches that exclude each other.
    [InlineData("if (flag) { app.UseHeadlessTenancy(); } else { app.UseAuthentication(); }")]
    [InlineData("if (flag) { app.UseHeadlessTenancy(); return; } app.UseAuthentication();")]
    [InlineData(
        "switch (flag) { case true: app.UseHeadlessTenancy(); break; default: app.UseAuthentication(); break; }"
    )]
    [InlineData("_ = flag ? app.UseHeadlessTenancy() : app.UseAuthentication();")]
    // The first one is already there.
    [InlineData("app.UseAuthentication(); app.UseHeadlessTenancy(); app.UseAuthentication();")]
    [InlineData(
        "if (flag) { app.UseAuthentication(); } app.UseHeadlessTenancy(); if (!flag) { app.UseAuthentication(); }"
    )]
    [InlineData("builder.UseAuthentication(); builder = builder.UseHeadlessTenancy(); builder.UseAuthentication();")]
    [InlineData(
        "builder.UseAuthentication(); builder = builder.UseRouting(); builder.UseHeadlessTenancy(); builder.UseAuthentication();"
    )]
    [InlineData(
        "if (app.UseAuthentication() is null) { return; } else { app.UseHeadlessTenancy(); app.UseAuthentication(); }"
    )]
    // An earlier round of the loop, or the case that jumps here, may have added it.
    [InlineData(
        "for (var i = 0; i < 2; i++) { if (flag) { app.UseAuthentication(); } else { app.UseHeadlessTenancy(); app.UseAuthentication(); } }"
    )]
    [InlineData(
        "switch (flag) { case true: app.UseAuthentication(); goto case false; case false: app.UseHeadlessTenancy(); app.UseAuthentication(); break; }"
    )]
    [InlineData(
        "app.UseAuthentication(); app.UseWhen(context => flag, branch => { branch.UseHeadlessTenancy(); branch.UseAuthentication(); });"
    )]
    [InlineData(
        "((IApplicationBuilder)app).New().UseAuthentication(); app.UseHeadlessTenancy(); app.UseAuthentication();"
    )]
    // The earlier call applies the default policy, when the application has one.
    [InlineData("app.UseCors(); app.UseOutputCache(); app.UseCors(\"spa\");")]
    // Methods of the same name that are not the middleware.
    [InlineData("app.UseHeadlessTenancy(1); app.UseAuthentication();")]
    public async Task should_accept_an_order_that_can_be_right(string statements)
    {
        (await _AnalyzeAsync(statements)).Should().BeEmpty();
    }

    private static string _TextAt(Diagnostic diagnostic) =>
        diagnostic.Location.SourceTree!.GetText().ToString(diagnostic.Location.SourceSpan);

    private Task<ImmutableArray<Diagnostic>> _AnalyzeAsync(string statements) =>
        MinimalApiHarness.AnalyzeAsync(
            new MiddlewareOrderAnalyzer(),
            $$"""
            using System;
            using Headless.Api;
            using Headless.Idempotency;
            using Microsoft.AspNetCore.Builder;

            public static class Host
            {
                public static void Configure(WebApplication app, WebApplication other, bool flag)
                {
                    IApplicationBuilder builder = app;
                    {{statements}}
                }

                private static IApplicationBuilder UseHeadlessTenancy(this IApplicationBuilder app, int version) => app;
            }
            """,
            AbortToken
        );
}
