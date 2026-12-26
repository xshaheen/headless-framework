// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Immutable;
using Headless.Analyzers;
using Headless.Testing.Tests;
using Microsoft.CodeAnalysis;

namespace Tests;

public sealed class ConditionalEndpointGroupAnalyzerTests : TestBase
{
    private const string _Manifest = "[assembly: Headless.Hosting.ModuleManifest(1, Module = typeof(AppModule))]";

    [Theory]
    [InlineData("if (dev) app.MapEndpoints<Debug>(); app.MapEndpoints();")]
    [InlineData("if (!dev) { } else { app.MapEndpoints<Debug>(); } app.MapEndpoints();")]
    [InlineData("_ = dev ? app.MapEndpoints<Debug>() : app; app.MapEndpoints();")]
    [InlineData("_ = dev && app.MapEndpoints<Debug>() is not null; app.MapEndpoints();")]
    [InlineData("_ = !dev || app.MapEndpoints<Debug>() is not null; app.MapEndpoints();")]
    [InlineData("switch (count) { case 1: app.MapEndpoints<Debug>(); break; } app.MapEndpoints();")]
    [InlineData("_ = count switch { 1 => app.MapEndpoints<Debug>(), _ => app }; app.MapEndpoints();")]
    [InlineData("if (dev) app.MapEndpoints<Debug>().MapEndpoints(); else app.MapEndpoints();")]
    // The other path returns early, after it mapped everything.
    [InlineData("if (!dev) { app.MapEndpoints(); return; } app.MapEndpoints<Debug>(); app.MapEndpoints();")]
    [InlineData("foreach (var i in new[] { 1 }) { if (dev) app.MapEndpoints<Debug>(); } app.MapEndpoints();")]
    [InlineData(
        "foreach (var i in new[] { 1 }) { if (!dev) continue; app.MapEndpoints<Debug>(); } app.MapEndpoints();"
    )]
    [InlineData("using (new Scope()) { if (dev) app.MapEndpoints<Debug>(); } app.MapEndpoints();")]
    [InlineData("Run(app, routes => { if (dev) routes.MapEndpoints<Debug>(); routes.MapEndpoints(); });")]
    [InlineData("Wire(); void Wire() { if (dev) app.MapEndpoints<Debug>(); app.MapEndpoints(); }")]
    // The module of the project maps the group as MapEndpoints() does.
    [InlineData("if (dev) app.MapEndpoints<Debug>(); app.MapEndpoints<AppModule>();")]
    [InlineData("if (dev) app.MapEndpoints<Debug>(); app.MapEndpoints<AppModule>(); app.MapEndpoints();")]
    // Adding the module on every path keeps its groups on every path.
    [InlineData("services.AddModule<AppModule>(); if (dev) app.MapEndpoints<Debug>(); app.MapEndpoints();")]
    public async Task should_report_a_condition_that_does_not_leave_the_group_out(string statements)
    {
        // when
        var diagnostics = await _AnalyzeAsync(statements);

        // then
        var diagnostic = diagnostics.Should().ContainSingle().Subject;
        diagnostic.Id.Should().Be("HE007");
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Error);
        diagnostic
            .GetMessage(CultureInfo.InvariantCulture)
            .Should()
            .Contain("MapEndpoints<Debug>()")
            .And.Contain("return early inside the Map method");
        diagnostic
            .Location.SourceTree!.GetText(AbortToken)
            .ToString(diagnostic.Location.SourceSpan)
            .Should()
            .EndWith("MapEndpoints<Debug>()");
    }

    [Theory]
    [InlineData("if (dev) app.MapEndpoints<AppModule>(); app.MapEndpoints();")]
    [InlineData("services.AddModule<AppModule>(); if (dev) app.MapEndpoints<AppModule>(); app.MapEndpoints();")]
    public async Task should_report_a_module_under_a_condition(string statements)
    {
        var diagnostic = (await _AnalyzeAsync(statements)).Should().ContainSingle().Subject;

        diagnostic.GetMessage(CultureInfo.InvariantCulture).Should().Contain("MapEndpoints<AppModule>()");
    }

    [Theory]
    [InlineData("app.MapEndpoints<Debug>(); app.MapEndpoints();")]
    // Every path maps the group by name.
    [InlineData("if (dev) admin.MapEndpoints<Debug>(); else app.MapEndpoints<Debug>(); app.MapEndpoints();")]
    [InlineData("(dev ? admin : app).MapEndpoints<Debug>(); app.MapEndpoints();")]
    [InlineData(
        "switch (count) { case 1: admin.MapEndpoints<Debug>(); break; default: app.MapEndpoints<Debug>(); break; } app.MapEndpoints();"
    )]
    [InlineData("if (dev) admin.MapEndpoints<AppModule>(); else app.MapEndpoints<AppModule>(); app.MapEndpoints();")]
    [InlineData("if (dev) admin.MapEndpoints<First>(); else app.MapEndpoints<Second>(); app.MapEndpoints();")]
    // The other path maps nothing, or never starts the host.
    [InlineData("if (!dev) return; app.MapEndpoints<Debug>(); app.MapEndpoints();")]
    [InlineData("if (!dev) throw new Exception(); app.MapEndpoints<Debug>(); app.MapEndpoints();")]
    [InlineData("if (dev) { app.MapEndpoints<Debug>(); app.MapEndpoints(); }")]
    // A loop, a using, a try, and a null check are no choice about the group.
    [InlineData("foreach (var i in new[] { 1 }) { app.MapEndpoints<Debug>(); } app.MapEndpoints();")]
    [InlineData("for (var i = 0; i < count; i++) { app.MapEndpoints<Debug>(); } app.MapEndpoints();")]
    [InlineData("while (count-- > 0) { app.MapEndpoints<Debug>(); } app.MapEndpoints();")]
    [InlineData("foreach (var i in new[] { 1 }) { if (i > 1) break; app.MapEndpoints<Debug>(); } app.MapEndpoints();")]
    [InlineData("using (new Scope()) { app.MapEndpoints<Debug>(); } app.MapEndpoints();")]
    [InlineData("try { app.MapEndpoints<Debug>(); } catch (Exception) { count++; } app.MapEndpoints();")]
    [InlineData("app?.MapEndpoints<Debug>(); app?.MapEndpoints();")]
    // Nothing here maps the rest.
    [InlineData("if (dev) app.MapEndpoints<Debug>();")]
    [InlineData("if (dev) app.MapEndpoints<Debug>(); Run(app, routes => routes.MapEndpoints());")]
    // The wrong order, which the application refuses at startup with its own message.
    [InlineData("app.MapEndpoints(); if (dev) app.MapEndpoints<Debug>();")]
    // The module is not there on the other path.
    [InlineData(
        "if (dev) services.AddModule<AppModule>(); if (dev) app.MapEndpoints<AppModule>(); app.MapEndpoints();"
    )]
    [InlineData("if (dev) services.AddModule<AppModule>(); if (dev) admin.MapEndpoints<Debug>(); app.MapEndpoints();")]
    // Another method of the same name.
    [InlineData("if (dev) Other.MapEndpoints<Debug>(); app.MapEndpoints();")]
    public async Task should_accept_correct_wiring(string statements)
    {
        (await _AnalyzeAsync(statements)).Should().BeEmpty();
    }

    [Fact]
    public async Task should_accept_a_condition_on_a_group_that_no_module_records()
    {
        // MapEndpoints() does not know the group, so the condition does leave it out.
        var diagnostics = await _AnalyzeAsync("if (dev) app.MapEndpoints<Debug>(); app.MapEndpoints();", manifest: "");

        diagnostics.Should().BeEmpty();
    }

    [Fact]
    public async Task should_accept_a_condition_in_generic_code_that_names_no_group()
    {
        var diagnostics = await _AnalyzeAsync(
            "",
            """
            public static class Generic
            {
                public static void Wire<TGroup>(IEndpointRouteBuilder app, bool dev) where TGroup : IEndpointGroup
                {
                    if (dev) app.MapEndpoints<TGroup>();
                    app.MapEndpoints();
                }
            }
            """
        );

        diagnostics.Should().BeEmpty();
    }

    [Theory]
    [InlineData("if (Env.Dev) endpoints.MapGroup(\"/debug\").MapEndpoints<Debug>();", true)]
    // The early return leaves out this group, and MapEndpoints() then maps the inner one by itself.
    [InlineData("if (!Env.Dev) return; endpoints.MapEndpoints<Debug>();", true)]
    [InlineData("endpoints.MapEndpoints<Debug>();", false)]
    [InlineData(
        "if (Env.Dev) endpoints.MapGroup(\"/d\").MapEndpoints<Debug>(); else endpoints.MapEndpoints<Debug>();",
        false
    )]
    public async Task should_treat_what_a_group_leaves_unmapped_as_mapped_later(string statements, bool isReported)
    {
        var diagnostics = await _AnalyzeAsync(
            "",
            $$"""
            public static class Env { public static bool Dev => true; }

            public sealed class Outer : IEndpointGroup
            {
                public static void Map(IEndpointRouteBuilder endpoints) { {{statements}} }
            }
            """
        );

        diagnostics.Should().HaveCount(isReported ? 1 : 0);
    }

    [Fact]
    public async Task should_accept_the_fix_the_message_names()
    {
        var diagnostics = await _AnalyzeAsync(
            "app.MapGroup(\"/tools\").MapEndpoints<Tools>(); app.MapEndpoints();",
            """
            public sealed class Tools : IEndpointGroup
            {
                public static void Map(IEndpointRouteBuilder endpoints)
                {
                    if (!endpoints.ServiceProvider.GetRequiredService<IHostEnvironment>().IsDevelopment()) return;

                    endpoints.MapGet("/tools", () => "ok");
                }
            }
            """
        );

        diagnostics.Should().BeEmpty();
    }

    private Task<ImmutableArray<Diagnostic>> _AnalyzeAsync(
        string statements,
        string types = "",
        string manifest = _Manifest
    ) =>
        MinimalApiHarness.AnalyzeAsync(
            new ConditionalEndpointGroupAnalyzer(),
            $$"""
            using System;
            using Headless.Api;
            using Headless.Hosting;
            using Microsoft.AspNetCore.Builder;
            using Microsoft.AspNetCore.Routing;
            using Microsoft.Extensions.DependencyInjection;
            using Microsoft.Extensions.Hosting;

            {{manifest}}

            public sealed class AppModule : IModule, IEndpointGroup
            {
                static void IModule.Register(IServiceCollection services) { }
                static void IEndpointGroup.Map(IEndpointRouteBuilder endpoints) { }
            }

            public sealed class Debug : IEndpointGroup
            {
                public static void Map(IEndpointRouteBuilder endpoints) { }
            }

            public abstract class SharedBase : IEndpointGroup
            {
                public static void Map(IEndpointRouteBuilder endpoints) { }
            }

            public sealed class First : SharedBase;
            public sealed class Second : SharedBase;

            public sealed class Scope : IDisposable { public void Dispose() { } }

            public static class Other { public static void MapEndpoints<T>() { } }

            {{types}}

            public static class Host
            {
                public static void Wire(IEndpointRouteBuilder app, IServiceCollection services, bool dev, int count)
                {
                    var admin = app.MapGroup("/admin");
                    {{statements}}
                }

                private static void Run(IEndpointRouteBuilder app, Action<IEndpointRouteBuilder> wire) => wire(app);
            }
            """,
            AbortToken
        );
}
