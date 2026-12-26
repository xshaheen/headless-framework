// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Modules.SourceGenerator;
using Headless.Testing.Tests;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Tests;

/// <summary>Covers how jobs join the module of their project: when it exists, what it leaves out, and what it states.</summary>
public sealed class JobModuleTests : TestBase
{
    private const string _Usings = """
        using System.Threading;
        using System.Threading.Tasks;
        using Headless.Jobs;

        """;

    private const string _Cleanup = """
        [Job("shop.cleanup")]
        public sealed class Cleanup : IJob
        {
            public ValueTask ExecuteAsync(JobContext context, CancellationToken cancellationToken) => default;
        }

        """;

    [Fact]
    public void should_register_jobs_from_the_module_and_state_each_one_as_a_fact()
    {
        // given
        const string source =
            _Usings
            + _Cleanup
            + """
                public sealed record ShipOrder(int Id);

                [Job("shop.ship")]
                public sealed class ShipOrderJob : IJob<ShipOrder>
                {
                    public ValueTask ExecuteAsync(JobContext<ShipOrder> context, CancellationToken cancellationToken) => default;
                }
                """;

        // when
        var driver = _Run("Shop.App", source, out var output);

        // then
        GeneratorTestHelper.Errors(output.GetDiagnostics(AbortToken)).Should().BeEmpty();
        GeneratorTestHelper
            .HintNames(driver)
            .Should()
            .BeEquivalentTo("AppModule.g.cs", "AppModule.Jobs.g.cs", "AppModule.Facts.g.cs");
        GeneratorTestHelper.Source(driver, "AppModule.g.cs").Should().Contain("RegisterJobs(services);");
        JobGeneratorTestHelper
            .FactsSource(driver)
            .Should()
            .Contain("""ModuleFact("job", typeof(global::Cleanup), Identity = "shop.cleanup")""")
            .And.Contain(
                """ModuleFact("job", typeof(global::ShipOrderJob), Identity = "shop.ship", Related = typeof(global::ShipOrder))"""
            );
    }

    [Fact]
    public void should_emit_and_report_nothing_about_jobs_when_the_project_does_not_ask_for_a_module()
    {
        // given a job that a rule reports
        var compilation = _Compile("Shop.App", _Usings + "[Job(\"shop.nothing\")] public sealed class NotAJob;");

        // when
        var driver = GeneratorTestHelper.Run(compilation, out _, property: "false");

        // then
        GeneratorTestHelper.HintNames(driver).Should().BeEmpty();
        driver.GetRunResult().Diagnostics.Should().BeEmpty();
    }

    [Theory]
    [InlineData("[Job(\"shop.broken\")] public sealed class Broken;", "HF009")]
    [InlineData(
        "[Job(\"shop.cleanup\")] public sealed class Broken : IJob { public ValueTask ExecuteAsync(JobContext c, CancellationToken t) => default; }",
        "HF005"
    )]
    public void should_keep_the_module_when_a_rule_reports_a_job(string broken, string id)
    {
        // given a host that names the module
        const string host = "public static class Host { public static object Module => typeof(Shop.App.AppModule); }";

        // when
        var driver = _Run("Shop.App", _Usings + _Cleanup + broken + host, out var output);

        // then
        driver.GetRunResult().Diagnostics.Select(diagnostic => diagnostic.Id).Should().AllBe(id).And.NotBeEmpty();
        GeneratorTestHelper
            .Errors(output.GetDiagnostics(AbortToken))
            .Should()
            .BeEmpty("the rule must be the only error of the build");
        JobGeneratorTestHelper.JobsSource(driver).Should().NotContain("global::Broken");
    }

    [Fact]
    public void should_register_the_jobs_of_a_project_named_jobs()
    {
        var driver = _Run("Jobs", _Usings + _Cleanup, out var output);

        GeneratorTestHelper.Errors(output.GetDiagnostics(AbortToken)).Should().BeEmpty();
        JobGeneratorTestHelper.JobsSource(driver).Should().Contain("\"shop.cleanup\"");
    }

    [Fact]
    public void should_warn_about_a_job_that_needs_a_type_that_does_not_exist_and_still_register_it()
    {
        // given a type that another source generator writes
        const string source =
            _Usings
            + """
                [Job("shop.report")]
                public sealed class Report(Generated.Clock clock) : IJob
                {
                    public ValueTask ExecuteAsync(JobContext context, CancellationToken cancellationToken) => default;
                }
                """;

        // when
        var driver = _Run("Shop.App", source, out _);

        // then
        var diagnostic = driver.GetRunResult().Diagnostics.Should().ContainSingle().Subject;
        diagnostic.Id.Should().Be("HA002");
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Warning);
        JobGeneratorTestHelper.JobsSource(driver).Should().Contain("\"shop.report\"");
    }

    [Fact]
    public void should_join_jobs_and_endpoint_groups_in_one_module()
    {
        // given
        var compilation = GeneratorTestHelper.CreateCompilation(
            "Shop.App",
            [
                ("Jobs.cs", _Usings + _Cleanup),
                (
                    "Endpoints.cs",
                    "public sealed class OrderEndpoints : Headless.Api.IEndpointGroup { public static void Map(Microsoft.AspNetCore.Routing.IEndpointRouteBuilder endpoints) { } }"
                ),
            ]
        );

        // when
        var driver = GeneratorTestHelper.Run(compilation, out var output);

        // then
        GeneratorTestHelper.Errors(output.GetDiagnostics(AbortToken)).Should().BeEmpty();
        GeneratorTestHelper
            .Source(driver, "AppModule.g.cs")
            .Should()
            .MatchRegex(@"RegisterEndpoints\(services\);\s+RegisterJobs\(services\);");
    }

    private static CSharpCompilation _Compile(string assembly, string source) =>
        JobGeneratorTestHelper.CreateCompilation(assembly, [("Jobs.cs", source)], []);

    private static GeneratorDriver _Run(string assembly, string source, out Compilation output) =>
        GeneratorTestHelper.Run(_Compile(assembly, source), out output);
}
