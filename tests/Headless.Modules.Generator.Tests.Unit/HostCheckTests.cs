// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Testing.Tests;
using Microsoft.CodeAnalysis;

namespace Tests;

/// <summary>Covers what two projects may not both own (HA020) and a request that nobody handles (HA022).</summary>
public sealed class HostCheckTests : TestBase
{
    private const string _AddBoth = """
        IServiceCollection services = new ServiceCollection();
        services.AddModule<Shop.One.AppModule>().AddModule<Shop.Two.AppModule>();

        """;

    private const string _Contracts = """
        namespace Shop.Contracts;
        public sealed record Placed(int Id);
        public sealed record Paid(int Id);
        public sealed record Quote(int Id);
        public sealed record Total(int Id) : IRequest<Result<int>>, IRequest<Result<string>>;
        public sealed record Place(int Id) : IRequest;
        public sealed record Box<T> : IRequest;
        public sealed class SharedAudit : IJobExecuteMiddleware
        {
            public ValueTask<Result> InvokeAsync(JobExecuteContext context, JobExecuteNext next, CancellationToken cancellationToken) => next(cancellationToken);
        }
        """;

    private static readonly MetadataReference _ContractsProject = HostTestProjects.Library(
        "Shop.Contracts",
        _Contracts
    );

    private static string _Job(string name, string identity, string? argument = null)
    {
        var argumentList = argument is null ? "" : $"<{argument}>";

        return $$"""
            [Job("{{identity}}")]
            public sealed class {{name}} : IJob{{argumentList}}
            {
                public ValueTask<Result> HandleAsync(JobContext{{argumentList}} context, CancellationToken cancellationToken) => default;
            }
            """;
    }

    private static string _Consumer(string lane, string name, string identity, string message) => $$"""
        [{{lane}}Consumer("{{identity}}")]
        public sealed class {{name}} : IConsume<{{message}}>
        {
            public ValueTask<Result> HandleAsync(ConsumeContext<{{message}}> context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
        }
        """;

    private static string _Responder(string name, string identity, string request) => $$"""
        [QueueConsumer("{{identity}}")]
        public sealed class {{name}} : IRespond<{{request}}, Quote>
        {
            public ValueTask<Result<Quote>> HandleAsync(ConsumeContext<{{request}}> context, CancellationToken cancellationToken) => default;
        }
        """;

    private static string _Answer(string name, string response) => $$"""
        public sealed class {{name}} : IRequestHandler<Total, Result<{{response}}>>
        {
            public ValueTask<Result<{{response}}>> HandleAsync(Total request, CancellationToken cancellationToken) => default;
        }
        """;

    // A public request that each of these projects compiles for itself, as with one linked source file.
    private static MetadataReference _ProjectWithPing(string name, string source) =>
        HostTestProjects.Library(
            name,
            $"namespace {name};\n{source}",
            [_ContractsProject],
            otherFile: "namespace Shop.Linked; public sealed record Ping : IRequest; public sealed record Page<T> : IRequest;"
        );

    private static MetadataReference _Project(string name, string source, string module = "public") =>
        HostTestProjects.Library(
            name,
            $"using Shop.Contracts;\nnamespace {name};\n{source}",
            [_ContractsProject],
            module
        );

    private const string _SendPing =
        "public static class Sender { public static ValueTask<Result> Go(ISender sender) => sender.Send(new Shop.Linked.Ping()); }";

    private static IReadOnlyList<string> _HostWithPing(string source, string one, string two) =>
        HostTestProjects.Host(
            source,
            [_ContractsProject, _ProjectWithPing("Shop.One", one), _ProjectWithPing("Shop.Two", two)]
        );

    private static IReadOnlyList<string> _Host(string source, string one, string two) =>
        HostTestProjects.Host(source, [_ContractsProject, _Project("Shop.One", one), _Project("Shop.Two", two)]);

    public static TheoryData<string, string, string, string> TwoOwners =>
        new()
        {
            {
                _Job("CloseOrders", "orders.close"),
                _Job("CloseAll", "orders.close"),
                "The job 'orders.close' has two owners in this host, so the application does not start: 'Shop.One.CloseOrders' in project 'Shop.One' and 'Shop.Two.CloseAll' in project 'Shop.Two'; delete one, or give one of them another identity;",
                "\"orders.close\""
            },
            {
                _Job("CloseOrders", "orders.close", "Placed"),
                _Job("AuditOrders", "orders.audit", "Placed"),
                "The job argument type 'Shop.Contracts.Placed' has two owners in this host, so the application does not start: 'Shop.One.CloseOrders' in project 'Shop.One' and 'Shop.Two.AuditOrders' in project 'Shop.Two'; delete one, or give one of them an argument type of its own;",
                "typeof(Shop.Contracts.Placed)"
            },
            {
                _Consumer("Bus", "Mail", "orders.mail", "Placed"),
                _Consumer("Bus", "Letter", "orders.mail", "Paid"),
                "The bus consumer 'orders.mail' has two owners",
                "\"orders.mail\""
            },
            {
                _Consumer("Queue", "Mail", "orders.mail", "Placed"),
                _Consumer("Queue", "Letter", "orders.mail", "Paid"),
                "The queue consumer 'orders.mail' has two owners",
                "\"orders.mail\""
            },
            {
                _Consumer("Queue", "Mail", "orders.mail", "Placed"),
                _Responder("Desk", "orders.mail", "Paid"),
                "The queue consumer 'orders.mail' has two owners",
                "\"orders.mail\""
            },
            {
                _Consumer("Queue", "Mail", "orders.mail", "Placed"),
                _Consumer("Queue", "Letter", "orders.letter", "Placed"),
                "The queue message 'Shop.Contracts.Placed' has two owners in this host, so the application does not start: 'Shop.One.Mail' in project 'Shop.One' and 'Shop.Two.Letter' in project 'Shop.Two'; delete one, or consume the message on the bus;",
                "typeof(Shop.Contracts.Placed)"
            },
            {
                _Consumer("Queue", "Mail", "orders.mail", "Placed"),
                _Responder("Desk", "orders.desk", "Placed"),
                "The queue message 'Shop.Contracts.Placed' has two owners",
                "typeof(Shop.Contracts.Placed)"
            },
            {
                HostTestProjects.Handler("Place", "PlaceHandler"),
                HostTestProjects.Handler("Place", "OtherHandler", "internal"),
                "The request 'Shop.Contracts.Place' has two owners in this host, so the application does not start: 'Shop.One.PlaceHandler' in project 'Shop.One' and 'Shop.Two.OtherHandler' in project 'Shop.Two'; delete one, or give one of them a request of its own;",
                "typeof(Shop.Contracts.Place)"
            },
        };

    [Theory]
    [MemberData(nameof(TwoOwners))]
    public void should_name_both_owners_of_one_identity(string one, string two, string expected, string subject)
    {
        _Host(_AddBoth, one, two)
            .Should()
            .ContainSingle()
            .Which.Should()
            .StartWith("HA020: " + expected)
            .And.EndWith(
                $"if the host never adds both modules at once, add [assembly: Headless.Hosting.HostCheckExemption(\"HA020\", {subject}, \"why this is deliberate\")]"
            );
    }

    public static TheoryData<string, string> TwoThings =>
        new()
        {
            { _Job("CloseOrders", "orders.close"), _Job("CloseAll", "orders.close-all") },
            { _Job("CloseOrders", "orders.close", "Placed"), _Job("CloseAll", "orders.close-all", "Paid") },
            // An identity belongs to one lane, and every bus consumer gets its own copy of the message.
            { _Consumer("Bus", "Mail", "orders.mail", "Placed"), _Consumer("Queue", "Mail", "orders.mail", "Placed") },
            {
                _Consumer("Bus", "Mail", "orders.mail", "Placed"),
                _Consumer("Bus", "Letter", "orders.letter", "Placed")
            },
            { _Consumer("Bus", "Mail", "orders.mail", "Placed"), _Job("Mail", "orders.mail") },
            { _Answer("TotalNumber", "int"), _Answer("TotalText", "string") },
        };

    [Theory]
    [MemberData(nameof(TwoThings))]
    public void should_accept_two_projects_that_own_two_things(string one, string two)
    {
        _Host(_AddBoth, one, two).Should().BeEmpty();
    }

    [Theory]
    [InlineData("Audit")]
    [InlineData("SharedAudit")]
    public void should_accept_two_projects_that_name_a_job_middleware(string middleware)
    {
        // Each module registers a middleware of its own project, and a middleware may serve the jobs of many projects.
        const string own = """
            public sealed class Audit : IJobExecuteMiddleware
            {
                public ValueTask<Result> InvokeAsync(JobExecuteContext context, JobExecuteNext next, CancellationToken cancellationToken) => next(cancellationToken);
            }

            """;

        _Host(
                _AddBoth,
                $"{own}[JobExecuteMiddleware<{middleware}>]\n{_Job("CloseOrders", "orders.close")}",
                $"{own}[JobExecuteMiddleware<{middleware}>]\n{_Job("CloseAll", "orders.close-all")}"
            )
            .Should()
            .BeEmpty();
    }

    [Fact]
    public void should_report_two_owners_where_one_is_a_framework_package()
    {
        // given a package that adds its own internal module in its setup
        var package = _Project(
            "Headless.Sample",
            _Job("CleanJob", "sample.clean").Replace("public sealed", "internal sealed", StringComparison.Ordinal)
                + "public static class SetupSample { public static void AddSample(this IServiceCollection services) => services.AddModule<AppModule>(); }",
            module: "internal"
        );
        const string source = """
            using Headless.Sample;
            new ServiceCollection().AddModule<Shop.One.AppModule>().AddSample();
            """;

        HostTestProjects
            .Host(source, [_ContractsProject, package, _Project("Shop.One", _Job("Clean", "sample.clean"))])
            .Should()
            .ContainSingle()
            .Which.Should()
            .StartWith(
                "HA020: The job 'sample.clean' has two owners in this host, so the application does not start: 'Headless.Sample.CleanJob' in project 'Headless.Sample' and 'Shop.One.Clean' in project 'Shop.One'"
            );
    }

    [Fact]
    public void should_report_a_project_and_the_host_that_own_one_identity()
    {
        var source =
            "new ServiceCollection().AddModule<Shop.One.AppModule>().AddModule<Shop.Host.AppModule>();"
            + _Job("Clean", "orders.close");

        HostTestProjects
            .Host(source, [_ContractsProject, _Project("Shop.One", _Job("CloseOrders", "orders.close"))])
            .Should()
            .ContainSingle()
            .Which.Should()
            .Contain("'Clean' in project 'Shop.Host' and 'Shop.One.CloseOrders' in project 'Shop.One'");
    }

    [Fact]
    public void should_not_count_a_module_that_nobody_adds_as_an_owner()
    {
        _Host(
                "new ServiceCollection().AddModule<Shop.One.AppModule>();",
                _Job("CloseOrders", "orders.close"),
                _Job("CloseAll", "orders.close")
            )
            .Should()
            .ContainSingle()
            .Which.Should()
            .StartWith("HA021: Nobody adds the module 'Shop.Two.AppModule'");
    }

    [Theory]
    [InlineData("public static ValueTask<Result> Go(ISender sender) => sender.Send(new Place(1));")]
    [InlineData("public static ValueTask<Result> Go(ISender sender, Place request) => sender.Send(request);")]
    [InlineData(
        "public static ValueTask<Result> Go(ISender sender) { var request = new Place(1); return sender.Send(request with { Id = 2 }); }"
    )]
    [InlineData(
        "public static Func<ISender, ValueTask<Result>> Go() => sender => sender.Send((new Place(1)), default);"
    )]
    public void should_report_a_request_that_only_a_library_sends_and_nobody_handles(string method)
    {
        _Host(
                _AddBoth,
                $"public static class Sender {{ {method} }}" + _Job("CloseOrders", "orders.close"),
                _Job("CloseAll", "orders.close-all")
            )
            .Should()
            .Equal(
                "HA022: The request 'Shop.Contracts.Place' is sent by 'Shop.One', and no project that this host references handles it, so the send throws; write a class that implements IRequestHandler for it, or reference the project that has one and add its module; if the host never sends it, add [assembly: Headless.Hosting.HostCheckExemption(\"HA022\", typeof(Shop.Contracts.Place), \"why this is deliberate\")]"
            );
    }

    [Fact]
    public void should_name_every_project_that_sends_the_request()
    {
        const string sender =
            "public static class Sender { public static ValueTask<Result> Go(ISender sender) => sender.Send(new Place(1)); }";

        _Host(_AddBoth, sender + _Job("A", "a.a"), sender + _Job("B", "b.b"))
            .Should()
            .ContainSingle()
            .Which.Should()
            .StartWith("HA022: The request 'Shop.Contracts.Place' is sent by 'Shop.One' and 'Shop.Two',");
    }

    [Fact]
    public void should_accept_a_request_that_another_project_handles()
    {
        _Host(
                _AddBoth + "await ((ISender)null!).Send(new Shop.Contracts.Place(1));",
                "public static class Sender { public static ValueTask<Result> Go(ISender sender) => sender.Send(new Place(1)); }"
                    + _Job("CloseOrders", "orders.close"),
                HostTestProjects.Handler("Place")
            )
            .Should()
            .BeEmpty();
    }

    [Theory]
    [InlineData("services.AddRequestHandler<Shop.Contracts.Place, Result, Shop.One.Left<int>>();", true)]
    // The sender finds no route for these, so the send throws.
    [InlineData("services.AddScoped<IRequestHandler<Shop.Contracts.Place>, Shop.One.Left<int>>();", false)]
    [InlineData(
        "services.AddScoped(typeof(IRequestHandler<Shop.Contracts.Place>), typeof(Shop.One.Left<int>));",
        false
    )]
    [InlineData("services.AddScoped(typeof(IRequestHandler<>), typeof(Shop.One.Left<>));", false)]
    public void should_accept_a_handler_that_the_module_left_out_only_when_the_application_adds_it_for_sends(
        string registration,
        bool isFound
    )
    {
        // given a generic handler, which the module of its project cannot register
        const string left = """
            public static class Sender { public static ValueTask<Result> Go(ISender sender) => sender.Send(new Place(1)); }
            public sealed class Left<T> : IRequestHandler<Place>
            {
                public ValueTask<Result> HandleAsync(Place request, CancellationToken cancellationToken) => default;
            }
            """;
        const string sent = "HA022: The request 'Shop.Contracts.Place' is sent by 'Shop.One'";

        var one = left + _Job("CloseOrders", "orders.close");
        var two = _Job("CloseAll", "orders.close-all");

        // then
        _Host(_AddBoth, one, two).Should().ContainSingle().Which.Should().StartWith(sent);

        var reported = _Host(_AddBoth + registration, one, two);

        if (isFound)
        {
            reported.Should().BeEmpty();
        }
        else
        {
            reported.Should().ContainSingle().Which.Should().StartWith(sent);
        }
    }

    [Theory]
    [InlineData("Shop.Linked.Ping")]
    [InlineData("Shop.Linked.Page<int>")]
    [InlineData("Shop.Contracts.Box<Shop.Linked.Ping[]>")]
    public void should_accept_two_projects_that_each_handle_their_own_request_of_one_name(string request)
    {
        _HostWithPing(_AddBoth, HostTestProjects.Handler(request), HostTestProjects.Handler(request))
            .Should()
            .BeEmpty();
    }

    [Fact]
    public void should_report_a_request_when_the_only_handler_is_for_another_type_of_its_name()
    {
        _HostWithPing(_AddBoth, _SendPing + _Job("A", "a.a"), HostTestProjects.Handler("Shop.Linked.Ping"))
            .Should()
            .ContainSingle()
            .Which.Should()
            .StartWith("HA022: The request 'Shop.Linked.Ping' is sent by 'Shop.One'")
            // The host cannot write typeof of a name that two of its references declare.
            .And.Contain("HostCheckExemption(\"HA022\", \"Shop.Linked.Ping\",");
    }

    [Theory]
    [InlineData("internal sealed record Ping : IRequest;", true)]
    [InlineData("internal sealed record Ping<T> : IRequest;", false)]
    public void should_not_take_the_handler_of_a_hidden_type_for_one_of_the_hosts_own_request(string own, bool isHidden)
    {
        // given a host that sends its own Ping, or the one of the project that handles it
        var reported = HostTestProjects.Host(
            $"new ServiceCollection().AddModule<Shop.One.AppModule>(); await ((ISender)null!).Send(new Shop.Linked.Ping()); namespace Shop.Linked {{ {own} }}",
            [_ContractsProject, _ProjectWithPing("Shop.One", HostTestProjects.Handler("Shop.Linked.Ping"))]
        );

        reported.Should().HaveCount(isHidden ? 1 : 0);
        reported
            .Should()
            .OnlyContain(message =>
                message.StartsWith(
                    "HA022: The request 'Shop.Linked.Ping' is sent by 'Shop.Host'",
                    StringComparison.Ordinal
                )
            );
    }

    [Fact]
    public void should_not_report_the_sends_of_a_module_that_nobody_adds()
    {
        // given a project whose code does not run in this host
        _Host(
                "[assembly: HostCheckExemption(\"HA021\", typeof(Shop.One.AppModule), \"Another host runs it.\")]\n"
                    + "new ServiceCollection().AddModule<Shop.Two.AppModule>();",
                "public static class Sender { public static ValueTask<Result> Go(ISender sender) => sender.Send(new Place(1)); }"
                    + _Job("CloseOrders", "orders.close"),
                _Job("CloseAll", "orders.close-all")
            )
            .Should()
            .BeEmpty();
    }

    [Theory]
    [InlineData("static ValueTask<Result> Go(ISender sender, IRequest request) => sender.Send(request);")]
    [InlineData(
        "static ValueTask<Result> Go<T>(ISender sender, T request) where T : IRequest => sender.Send(request);"
    )]
    [InlineData("static void Go(Mailer mailer) => mailer.Send(new Shop.Contracts.Paid(1));")]
    [InlineData(
        "static void Go(IServiceProvider services) => services.GetRequiredService<IRequestHandler<Shop.Contracts.Place>>();"
    )]
    public void should_not_read_a_send_where_the_request_is_not_named(string method)
    {
        _Host(
                _AddBoth + method + "public sealed class Mailer { public void Send(object message) { } }",
                _Job("CloseOrders", "orders.close"),
                _Job("CloseAll", "orders.close-all")
            )
            .Should()
            .BeEmpty();
    }
}
