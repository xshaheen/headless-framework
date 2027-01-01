// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Primitives;
using Headless.Testing.Tests;
using Microsoft.CodeAnalysis;

namespace Tests;

/// <summary>
/// Covers when a project is checked as a host, and which facts the host reads from its references. Every reference is a
/// reference assembly, as in a real build.
/// </summary>
public sealed class HostStepTests : TestBase
{
    private const string _Empty = "return;";

    private const string _PipelineSetup = """
        public static class SetupPipeline
        {
            public static void UseHeadless(this object app, Action<object>? configure = null) { }
        }
        """;

    private static readonly MetadataReference _ServiceDefaults = HostTestProjects.Library(
        "Headless.Api.ServiceDefaults",
        _PipelineSetup
    );

    private static readonly MetadataReference _Reports = HostTestProjects.Library(
        "Shop.Reports",
        "namespace Shop.Reports; public sealed record MakeReport : IRequest;" + HostTestProjects.Handler("MakeReport")
    );

    private static readonly MetadataReference _Orders = HostTestProjects.Library(
        "Shop.Orders",
        "namespace Shop.Orders; public sealed record PlaceOrder : IRequest;" + HostTestProjects.Handler("PlaceOrder")
    );

    private static readonly MetadataReference _Infrastructure = HostTestProjects.Library(
        "Shop.Infrastructure",
        """
        namespace Shop.Infrastructure;
        public static class Setup
        {
            public static void AddShop(this IServiceCollection services) => services.AddModule<Shop.Orders.AppModule>();
        }
        """,
        [_Orders]
    );

    [Fact]
    public void should_report_a_referenced_module_that_nobody_adds()
    {
        var reported = HostTestProjects.Host(
            "new ServiceCollection().AddModule<Shop.Orders.AppModule>();",
            [_Orders, _Reports]
        );

        reported
            .Should()
            .Equal(
                "HA021: Nobody adds the module 'Shop.Reports.AppModule', so nothing that project 'Shop.Reports' declares runs in this host: add it where the host registers its services, with services.AddModule<Shop.Reports.AppModule>(); if the host leaves it out on purpose, add [assembly: Headless.Hosting.HostCheckExemption(\"HA021\", typeof(Shop.Reports.AppModule), \"why this is deliberate\")]"
            );
    }

    [Fact]
    public void should_report_the_module_of_the_host_itself_when_nobody_adds_it()
    {
        var source = $$"""
            new ServiceCollection().AddModule<Shop.Orders.AppModule>();
            public sealed record Ping : IRequest;
            {{HostTestProjects.Handler("Ping")}}
            """;

        HostTestProjects
            .Host(source, [_Orders])
            .Should()
            .ContainSingle()
            .Which.Should()
            .StartWith("HA021: Nobody adds the module 'Shop.Host.AppModule'");
    }

    [Theory]
    [InlineData("services.AddModule<Shop.Orders.AppModule>(); services.AddModule<Shop.Reports.AppModule>();")]
    [InlineData(
        "if (args.Length > 0) { services.AddModule<Shop.Orders.AppModule>(); } services.AddModule<Shop.Reports.AppModule>();"
    )]
    [InlineData(
        "services.AddModule<Shop.Orders.AppModule>().AddModule<Reports>();",
        "using Reports = Shop.Reports.AppModule;"
    )]
    [InlineData(
        "SetupModules.AddModule<Shop.Orders.AppModule>(services); services?.AddModule<AppModule>();",
        "using Shop.Reports;"
    )]
    [InlineData("services.AddModule<global::Shop.Orders.AppModule>(); Feature.Add<Shop.Reports.AppModule>(services);")]
    public void should_accept_every_way_to_add_a_module(string statements, string usings = "")
    {
        var source = $$"""
            {{usings}}
            IServiceCollection services = new ServiceCollection();
            {{statements}}
            public static class Feature
            {
                public static void Add<TModule>(IServiceCollection services) where TModule : IModule => services.AddModule<TModule>();
            }
            """;

        HostTestProjects.Host(source, [_Orders, _Reports]).Should().BeEmpty();
    }

    [Theory]
    [InlineData("", "services.AddModule<Shop.Host.AppModule>();")]
    [InlineData("using Shop.Host;", "services.AddModule<AppModule>();")]
    [InlineData("using Own = Shop.Host.AppModule;", "services.AddModule<Own>();")]
    [InlineData("", "Shop.Host.Features.Setup.Add(services);")]
    public void should_see_that_the_host_adds_its_own_module(string usings, string statement)
    {
        // given the module of the host, which exists only after the generator ran
        var source = $$"""
            {{usings}}
            IServiceCollection services = new ServiceCollection();
            services.AddModule<Shop.Orders.AppModule>();
            {{statement}}

            namespace Shop.Host
            {
                public sealed record Ping : IRequest;
                {{HostTestProjects.Handler("Ping")}}
            }

            namespace Shop.Host.Features
            {
                public static class Setup
                {
                    {{(statement.Contains("Setup", StringComparison.Ordinal)
                        ? "public static void Add(IServiceCollection services) => services.AddModule<AppModule>();"
                        : "")}}
                }
            }
            """;

        HostTestProjects.Host(source, [_Orders]).Should().BeEmpty();
    }

    [Fact]
    public void should_bind_a_bare_module_name_to_the_own_module_before_the_one_of_a_using()
    {
        // given a call inside the namespace of the own module, in a file that also imports the module of another project
        const string source = """
            using Headless.Primitives;
            using Shop.Orders;

            namespace Shop.Host.Startup;

            public static class Program
            {
                public static void Main() => new ServiceCollection().AddModule<AppModule>();
            }

            public sealed record Ping : IRequest;
            public sealed class PingHandler : IRequestHandler<Ping>
            {
                public ValueTask<Result> HandleAsync(Ping request, CancellationToken cancellationToken) => default;
            }
            """;

        HostTestProjects
            .Host(source, [_Orders])
            .Should()
            .ContainSingle()
            .Which.Should()
            .StartWith("HA021: Nobody adds the module 'Shop.Orders.AppModule'");
    }

    [Fact]
    public void should_check_a_host_whose_modules_are_all_added_by_an_infrastructure_project()
    {
        const string source = "using Shop.Infrastructure; new ServiceCollection().AddShop();";

        HostTestProjects.Host(source, [_Orders, _Infrastructure]).Should().BeEmpty();
        HostTestProjects
            .Host(source, [_Orders, _Infrastructure, _Reports])
            .Should()
            .ContainSingle()
            .Which.Should()
            .StartWith("HA021: Nobody adds the module 'Shop.Reports.AppModule'");
    }

    [Fact]
    public void should_count_a_module_added_only_through_a_wrapper_method_of_another_project()
    {
        // given a wrapper that adds whatever module its caller names, called in a project that is neither
        var wrapper = HostTestProjects.Library(
            "Shop.Building",
            """
            namespace Shop.Building;
            public static class Features
            {
                public static void AddFeature<TModule>(this IServiceCollection services) where TModule : IModule =>
                    services.AddModule<TModule>();
            }
            """
        );
        var caller = HostTestProjects.Library(
            "Shop.Composition",
            """
            using Shop.Building;
            namespace Shop.Composition;
            public static class Setup
            {
                public static void Add(IServiceCollection services)
                {
                    services.AddFeature<Shop.Reports.AppModule>();
                    services.AddFeature<Shop.Orders.AppModule>();
                }
            }
            """,
            [_Orders, _Reports, wrapper]
        );

        HostTestProjects.Host(_Empty, [_Orders, _Reports, wrapper, caller]).Should().BeEmpty();
    }

    [Theory]
    [InlineData("app.UseHeadless();")]
    [InlineData("app.UseHeadless(static options => options.ToString());")]
    [InlineData("SetupPipeline.UseHeadless(app);")]
    public void should_report_every_module_when_an_application_that_serves_requests_adds_none(string statement)
    {
        HostTestProjects
            .Host(_Pipeline(statement), [_Orders, _Reports, _ServiceDefaults])
            .Should()
            .SatisfyRespectively(
                first => first.Should().StartWith("HA021: Nobody adds the module 'Shop.Orders.AppModule'"),
                second =>
                    second
                        .Should()
                        .StartWith("HA021: Nobody adds the module 'Shop.Reports.AppModule'")
                        .And.Contain("with services.AddModule<Shop.Reports.AppModule>()")
            );
    }

    [Fact]
    public void should_accept_an_application_that_serves_requests_and_has_no_module_to_add()
    {
        HostTestProjects.Host(_Pipeline("app.UseHeadless();"), [_ServiceDefaults]).Should().BeEmpty();
    }

    [Fact]
    public void should_ask_only_for_modules_in_an_application_that_adds_none()
    {
        // given an application that sends its requests to its own implementation of ISender
        var source =
            "_ = ((ISender)null!).Send(new Ping());"
            + _Pipeline("app.UseHeadless();")
            + "public sealed record Ping : IRequest;";

        HostTestProjects.Host(source, [_ServiceDefaults]).Should().BeEmpty();
    }

    [Fact]
    public void should_not_check_an_application_with_a_pipeline_method_of_its_own_and_the_same_name()
    {
        HostTestProjects.Host(_Pipeline("app.UseHeadless();") + _PipelineSetup, [_Orders, _Reports]).Should().BeEmpty();
    }

    [Fact]
    public void should_not_check_a_tool_that_serves_no_request_and_adds_nothing()
    {
        // given a migration tool, which references the projects of its contexts and runs none of their features
        HostTestProjects
            .Host(
                "await RunHeadlessAsync(args); static Task RunHeadlessAsync(string[] args) => Task.CompletedTask;",
                [_Orders, _Reports]
            )
            .Should()
            .BeEmpty();
    }

    [Theory]
    [InlineData("public sealed partial class LibModule : IModule;")]
    [InlineData(
        "public sealed class LibModule : IModule { public static void Register(IServiceCollection services) { } }"
    )]
    public void should_not_treat_a_tool_as_a_host_when_a_referenced_library_adds_its_own_empty_or_handwritten_module(
        string moduleDeclaration
    )
    {
        // given a library whose own module is omitted from its manifest (empty generated or hand-written) and added in its setup
        var library = HostTestProjects.Library(
            "Shop.Library",
            $$"""
            namespace Shop.Library;
            {{moduleDeclaration}}
            public static class Setup
            {
                public static void AddLibrary(this IServiceCollection services) => services.AddModule<LibModule>();
            }
            """,
            module: ""
        );

        // when a non-host executable references both that library and a real module project
        HostTestProjects
            .Host(
                "await RunHeadlessAsync(args); static Task RunHeadlessAsync(string[] args) => Task.CompletedTask;",
                [library, _Orders]
            )
            .Should()
            .BeEmpty();
    }

    [Fact]
    public void should_not_check_a_test_host_that_serves_requests_and_adds_nothing()
    {
        HostTestProjects
            .Host(_Pipeline("app.UseHeadless();"), [_Orders, _Reports, _ServiceDefaults], isTrue: "IsTestProject")
            .Should()
            .BeEmpty();
    }

    private static string _Pipeline(string statement) => $$"""
        var app = new object();
        {{statement}}

        """;

    [Fact]
    public void should_not_check_a_library_that_adds_one_module_and_references_another()
    {
        HostTestProjects
            .Host(
                "public static class Setup { public static void Add(IServiceCollection services) => services.AddModule<Shop.Orders.AppModule>(); }",
                [_Orders, _Reports],
                kind: OutputKind.DynamicallyLinkedLibrary
            )
            .Should()
            .BeEmpty();
    }

    [Theory]
    [InlineData("IsTestProject")]
    [InlineData("IsTestingPlatformApplication")]
    public void should_not_check_a_test_host_that_adds_a_subset(string property)
    {
        HostTestProjects
            .Host("new ServiceCollection().AddModule<Shop.Orders.AppModule>();", [_Orders, _Reports], isTrue: property)
            .Should()
            .BeEmpty();
    }

    [Theory]
    [InlineData("services.AddModule<AppModule>();")]
    [InlineData("services.ConfigureJobs(static jobs => jobs.AddModule<AppModule>());")]
    public void should_not_check_a_tool_that_references_a_framework_package_and_adds_nothing(string statement)
    {
        // given a package that adds its own module inside its setup, and a module that nobody adds
        var package = HostTestProjects.Library(
            "Headless.Sample",
            $$"""
            namespace Headless.Sample;
            [Job("sample.clean")]
            internal sealed class CleanJob : IJob
            {
                public ValueTask<Result> HandleAsync(JobContext context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
            }
            public static class SetupSample
            {
                public static void AddSample(this IServiceCollection services) { {{statement}} }
            }
            """,
            module: "internal"
        );

        HostTestProjects.Host(_Empty, [package, _Reports]).Should().BeEmpty();
        // The same package does not hide the mistake of a host.
        HostTestProjects
            .Host("new ServiceCollection().AddModule<Shop.Orders.AppModule>();", [package, _Orders, _Reports])
            .Should()
            .ContainSingle()
            .Which.Should()
            .StartWith("HA021: Nobody adds the module 'Shop.Reports.AppModule'");
    }

    [Fact]
    public void should_say_that_only_the_project_itself_can_add_an_internal_module()
    {
        var library = HostTestProjects.Library(
            "Shop.Audit",
            "namespace Shop.Audit; public sealed record Audit : IRequest;" + HostTestProjects.Handler("Audit"),
            module: "internal"
        );

        HostTestProjects
            .Host("new ServiceCollection().AddModule<Shop.Orders.AppModule>();", [_Orders, library])
            .Should()
            .ContainSingle()
            .Which.Should()
            .StartWith("HA021: Nobody adds the module 'Shop.Audit.AppModule'")
            .And.Contain(
                "only project 'Shop.Audit' can name it, so call services.AddModule<Shop.Audit.AppModule>() in a setup method"
            )
            .And.Contain("HostCheckExemption(\"HA021\", \"Shop.Audit.AppModule\", ");
    }

    [Fact]
    public void should_read_a_project_once_when_the_host_references_it_on_two_paths()
    {
        // given one project behind two others, and both of its copies in the reference list
        var copy = HostTestProjects.Library(
            "Shop.Orders",
            "namespace Shop.Orders; public sealed record PlaceOrder : IRequest;"
                + HostTestProjects.Handler("PlaceOrder")
        );
        var left = HostTestProjects.Library(
            "Shop.Left",
            "public static class Left { public static Type Order => typeof(Shop.Orders.PlaceOrder); }",
            [_Orders]
        );
        var right = HostTestProjects.Library(
            "Shop.Right",
            "public static class Right { public static Type Order => typeof(Shop.Orders.PlaceOrder); }",
            [_Orders]
        );

        HostTestProjects
            .Host("new ServiceCollection().AddModule<Shop.Orders.AppModule>();", [_Orders, copy, left, right])
            .Should()
            .BeEmpty();
    }

    [Fact]
    public void should_read_the_facts_of_a_project_that_declares_no_module()
    {
        // given an infrastructure project that adds the modules and declares none of its own
        var infrastructure = HostTestProjects.Library(
            "Shop.Infrastructure",
            """
            namespace Shop.Infrastructure;
            public static class Setup
            {
                public static void AddShop(this IServiceCollection services) => services.AddModule<Shop.Orders.AppModule>();
            }
            public sealed class SecondHandler : IRequestHandler<Shop.Orders.PlaceOrder>
            {
                public ValueTask<Result> HandleAsync(Shop.Orders.PlaceOrder request, CancellationToken cancellationToken) => default;
            }
            """,
            [_Orders],
            module: ""
        );

        HostTestProjects.Host(_Empty, [_Orders, infrastructure]).Should().BeEmpty();
        HostTestProjects
            .Host(_Empty, [_Orders, infrastructure, _Reports])
            .Should()
            .ContainSingle()
            .Which.Should()
            .StartWith("HA021: Nobody adds the module 'Shop.Reports.AppModule'");
    }

    [Fact]
    public void should_check_a_host_that_declares_no_module()
    {
        HostTestProjects
            .Host("new ServiceCollection().AddModule<Shop.Orders.AppModule>();", [_Orders, _Reports], module: "")
            .Should()
            .ContainSingle()
            .Which.Should()
            .StartWith("HA021");
    }

    [Theory]
    [InlineData(
        0,
        "'Shop.Old', because its generated facts have format 0 and this build reads format 1; update the Headless packages of 'Shop.Old' and build it again"
    )]
    [InlineData(
        2,
        "'Shop.Old', because its generated facts have format 2 and this build reads format 1; update the Headless packages of the host"
    )]
    public void should_warn_about_facts_in_another_format_and_leave_out_what_they_may_hold(int format, string expected)
    {
        // given a project in another format, which may add any module and handle any request
        var other = HostTestProjects.Library(
            "Shop.Old",
            $$"""
            [assembly: ModuleManifest({{format}})]
            [assembly: ModuleFact("job", typeof(string), Identity = "a.b")]
            public static class Old { public static Type Report => typeof(Shop.Reports.MakeReport); }
            """,
            [_Reports],
            module: ""
        );
        const string source = """
            new ServiceCollection().AddModule<Shop.Orders.AppModule>();
            await ((ISender)null!).Send(new Ping());
            public sealed record Ping : IRequest;
            """;

        // when
        var reported = HostTestProjects.Host(source, [_Orders, _Reports, other]);

        // then
        reported
            .Should()
            .ContainSingle()
            .Which.Should()
            .StartWith("HA023: The host checks skip project " + expected)
            .And.EndWith("HostCheckExemption(\"HA023\", \"Shop.Old\", \"why this is deliberate\")]");
        HostTestProjects
            .Host(
                "[assembly: HostCheckExemption(\"HA023\", \"Shop.Old\", \"It is a tool.\")]\n" + source,
                [_Orders, _Reports, other]
            )
            .Should()
            .BeEmpty();
    }

    [Fact]
    public void should_ignore_a_kind_of_fact_and_a_property_that_it_does_not_know()
    {
        // given a package whose attribute has two more properties, in the same format
        var checks = HostTestProjects.Compile(
            "Headless.Checks",
            """
            namespace Headless.Hosting
            {
                public interface IModule { }
                public sealed class ModuleManifestAttribute(int factFormat) : Attribute { public int FactFormat => factFormat; public Type? Module { get; set; } }
                [AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]
                public sealed class ModuleFactAttribute(string kind, Type subject) : Attribute
                {
                    public string Kind => kind;
                    public Type Subject => subject;
                    public string? Identity { get; set; }
                    public Type? Related { get; set; }
                    public string? Member { get; set; }
                    public bool Retired { get; set; }
                }
            }
            """,
            references: null,
            OutputKind.DynamicallyLinkedLibrary,
            module: ""
        );
        using var image = new MemoryStream();
        checks.Emit(image, cancellationToken: AbortToken).Success.Should().BeTrue();
        image.Position = 0;

        var library = HostTestProjects.Compile(
            "Shop.Topics",
            """
            [assembly: ModuleManifest(1)]
            [assembly: ModuleFact("committed-topic", typeof(string), Identity = "orders.placed", Member = "Placed")]
            [assembly: ModuleFact("signal-topic", typeof(string), Retired = true)]
            [assembly: ModuleFact("job", typeof(string), Identity = "a.b", Member = "Placed", Retired = true)]
            """,
            references: null,
            OutputKind.DynamicallyLinkedLibrary
        );
        library = library
            .RemoveReferences(
                library.References.Where(reference =>
                    reference.Display!.EndsWith("Headless.Checks.dll", StringComparison.Ordinal)
                )
            )
            .AddReferences(MetadataReference.CreateFromStream(image));
        using var emitted = new MemoryStream();
        library
            .Emit(emitted, cancellationToken: AbortToken)
            .Diagnostics.Where(x => x.Severity == DiagnosticSeverity.Error)
            .Should()
            .BeEmpty();

        // when the host builds against the attribute it knows
        var reported = HostTestProjects.Host(
            "new ServiceCollection().AddModule<Shop.Orders.AppModule>();",
            [_Orders, MetadataReference.CreateFromImage(emitted.ToArray())]
        );

        // then
        reported.Should().BeEmpty();
    }
}
