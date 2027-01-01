// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Modules.Generator;
using Headless.Primitives;
using Headless.Testing.Tests;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Tests;

/// <summary>Covers how jobs join the module of their project: when it exists, what it leaves out, and what it states.</summary>
public sealed class JobModuleTests : TestBase
{
    private const string _Usings = """
        using System.Threading;
        using System.Threading.Tasks;
        using Headless.Jobs;
        using Headless.Primitives;

        """;

    private const string _Cleanup = """
        [Job("shop.cleanup")]
        public sealed class Cleanup : IJob
        {
            public ValueTask<Result> ExecuteAsync(JobContext context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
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
                    public ValueTask<Result> ExecuteAsync(JobContext<ShipOrder> context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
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
    public void should_emit_and_report_nothing_about_jobs_when_the_project_declares_no_module()
    {
        // given a job that a rule reports
        var compilation = _Compile(
            "Shop.App",
            _Usings + "[Job(\"shop.nothing\")] public sealed class NotAJob;",
            module: ""
        );

        // when
        var driver = GeneratorTestHelper.Run(compilation, out _);

        // then
        GeneratorTestHelper.HintNames(driver).Should().BeEmpty();
        driver.GetRunResult().Diagnostics.Should().BeEmpty();
    }

    [Theory]
    [InlineData("[Job(\"shop.broken\")] public sealed class Broken;", "HF009")]
    [InlineData(
        "[Job(\"shop.cleanup\")] public sealed class Broken : IJob { public ValueTask<Result> ExecuteAsync(JobContext c, CancellationToken t) => default; }",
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
    public void should_register_a_job_that_needs_a_type_that_does_not_exist()
    {
        // given a type that another source generator writes
        const string source =
            _Usings
            + """
                [Job("shop.report")]
                public sealed class Report(Generated.Clock clock) : IJob
                {
                    public ValueTask<Result> ExecuteAsync(JobContext context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
                }
                """;

        // when
        var driver = _Run("Shop.App", source, out _);

        // then
        driver.GetRunResult().Diagnostics.Should().BeEmpty();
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

    [Theory]
    [InlineData("public", Accessibility.Public)]
    [InlineData("internal", Accessibility.Internal)]
    public void should_let_a_referencing_project_read_the_same_facts_from_either_module(
        string modifier,
        Accessibility accessibility
    )
    {
        // given a package with a job that its importer cannot name either
        var package = JobGeneratorTestHelper.EmitReference(
            "Shop.Package",
            _Usings + _Cleanup.Replace("public sealed class", "internal sealed class", StringComparison.Ordinal),
            out _,
            modifier
        );
        const string host =
            _Usings
            + """
                [assembly: JobExecuteMiddleware<Audit>(Function = "shop.cleanup")]

                public sealed class Audit : IJobExecuteMiddleware
                {
                    public ValueTask<Result> InvokeAsync(JobExecuteContext c, JobExecuteNext next, CancellationToken t) => next(t);
                }
                """;
        var compilation = JobGeneratorTestHelper.CreateCompilation("Shop.App", [("Host.cs", host)], [package]);

        // when the rule that reads the package's facts, HF014, looks for the job
        var driver = GeneratorTestHelper.Run(compilation, out var output);

        // then
        driver.GetRunResult().Diagnostics.Should().BeEmpty();
        GeneratorTestHelper.Errors(output.GetDiagnostics(AbortToken)).Should().BeEmpty();

        var attributes = ((IAssemblySymbol)output.GetAssemblyOrModuleSymbol(package)!).GetAttributes();
        var module = (INamedTypeSymbol)
            attributes
                .Single(attribute => attribute.AttributeClass!.Name is "ModuleManifestAttribute")
                .NamedArguments.Single()
                .Value.Value!;
        module.ToDisplayString().Should().Be("Shop.Package.AppModule");
        module.TypeKind.Should().Be(TypeKind.Class, "an unresolved type would be an error type");
        module.DeclaredAccessibility.Should().Be(accessibility);
        attributes
            .Single(attribute => attribute.AttributeClass!.Name is "ModuleFactAttribute")
            .ConstructorArguments.Select(argument => argument.Value!.ToString())
            .Should()
            .Equal("job", "Cleanup");
    }

    [Theory]
    // A public module takes the name from the host: in silence when the host imports only the package, and with an
    // ambiguity when it imports both.
    [InlineData("public", "using Shop.Package;", "Shop.Package.AppModule", null)]
    [InlineData("public", "using Shop.Package; using Shop.App;", null, "CS0104")]
    [InlineData("internal", "using Shop.Package;", null, "CS0122")]
    [InlineData("internal", "using Shop.Package; using Shop.App;", "Shop.App.AppModule", null)]
    public void should_never_bind_the_host_to_the_internal_module_of_a_package_it_imports(
        string modifier,
        string imports,
        string? expectedModule,
        string? expectedError
    )
    {
        // given
        var package = JobGeneratorTestHelper.EmitReference("Shop.Package", _Usings + _Cleanup, out _, modifier);
        var source =
            imports
            + _Usings
            + """
                public static class Host { public static object Module => typeof(AppModule); }

                [Job("shop.report")]
                public sealed class Report : IJob
                {
                    public ValueTask<Result> ExecuteAsync(JobContext context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
                }
                """;
        var compilation = JobGeneratorTestHelper.CreateCompilation("Shop.App", [("Host.cs", source)], [package]);

        // when
        GeneratorTestHelper.Run(compilation, out var output);

        // then
        var errors = GeneratorTestHelper.Errors(output.GetDiagnostics(AbortToken)).Select(error => error.Id);
        errors.Should().Equal(expectedError is null ? [] : [expectedError]);

        if (expectedModule is not null)
        {
            var tree = output.SyntaxTrees.Single(tree =>
                string.Equals(tree.FilePath, "Host.cs", StringComparison.Ordinal)
            );
            var named = tree.GetRoot(AbortToken).DescendantNodes().OfType<TypeOfExpressionSyntax>().Single().Type;
            output
                .GetSemanticModel(tree)
                .GetTypeInfo(named, AbortToken)
                .Type!.ToDisplayString()
                .Should()
                .Be(expectedModule);
        }
    }

    private static CSharpCompilation _Compile(string assembly, string source, string module = "public") =>
        JobGeneratorTestHelper.CreateCompilation(assembly, [("Jobs.cs", source)], [], module);

    private static GeneratorDriver _Run(string assembly, string source, out Compilation output) =>
        GeneratorTestHelper.Run(_Compile(assembly, source), out output);
}
