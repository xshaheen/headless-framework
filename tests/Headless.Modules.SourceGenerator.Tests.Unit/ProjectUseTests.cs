// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Testing.Tests;
using Microsoft.CodeAnalysis;

namespace Tests;

/// <summary>Covers the facts a project states about what it adds, sends, and handles by hand, for the build of a host.</summary>
public sealed class ProjectUseTests : TestBase
{
    private const string _Requests = """
        public sealed record Order(int Id) : IRequest;
        public sealed record Page<T>(int Id) : IRequest<T>;
        public readonly record struct Small(int Id) : IRequest;
        file sealed record Hidden : IRequest;
        public static class Routes
        {
            public static void MapPostRequest<TRequest, TResponse>(this object routes, string pattern) { }
            public static void MapDeleteRequest<TRequest>(this object routes, string pattern) { }
            public static void MapPutRequestFromParameters<TRequest>(this object routes, string pattern) { }
            public static Task DispatchAsync(this ISender sender, IRequest? request) => Task.CompletedTask;
        }
        public abstract class Controller
        {
            protected Task<int> Ok(IRequest? request, CancellationToken token = default) => Task.FromResult(1);
            protected Task<int> NoContent(IRequest? request) => Task.FromResult(1);
        }
        """;

    private const string _Subscriber = """
        public sealed record Placed(int Id);
        public static class Topics { public static readonly SignalTopic<Placed> Placed = new("orders.placed"); }

        """;

    [Theory]
    [InlineData("static void Go(object routes) => routes.MapPostRequest<Order, int>(\"/orders\");", "Order")]
    [InlineData("static void Go(object routes) => routes.MapDeleteRequest<Order>(\"/orders\");", "Order")]
    [InlineData(
        "static void Go(object routes) => routes.MapPutRequestFromParameters<Page<string>>(\"/orders\");",
        "Page<string>"
    )]
    [InlineData("static Task Go(ISender sender, Order? order) => sender.DispatchAsync(order);", "Order")]
    [InlineData("static async Task Go(ISender? sender) => await sender!.Send(new Page<int[]>(1));", "Page<int[]>")]
    [InlineData(
        "static async Task Go(ISender sender) => await sender.Send(request: new Order(1), cancellationToken: default);",
        "Order"
    )]
    [InlineData("static async Task Go(ISender sender) { Order order = new(1); await sender.Send(order); }", "Order")]
    [InlineData(
        "static async Task Go(ISender sender) { async Task Inner(Order order) => await sender.Send(order); await Inner(new(1)); }",
        "Order"
    )]
    [InlineData(
        "static async Task Go(ISender sender) { await sender.Send(Make()); static Order Make() => new(1); }",
        "Order"
    )]
    [InlineData(
        "static Task Go(ISender sender, Small request) { return Run(request => sender.DispatchAsync(request)); static Task Run(Func<Order, Task> send) => send(new(1)); }",
        "Order"
    )]
    [InlineData(
        "static Task Go(ISender sender, Small request) { return Inner(sender); static Task Inner(ISender sender) { var request = new Order(1); return sender.DispatchAsync(request); } }",
        "Order"
    )]
    [InlineData(
        "static Task Go(ISender sender, Order request) { return Run(() => sender.DispatchAsync(request)); static Task Run(Func<Task> send) => send(); }",
        "Order"
    )]
    public void should_state_the_request_that_a_place_sends(string method, string request)
    {
        _Facts($"public static class Sender {{ {method} }}", "request-sent")
            .Should()
            .Equal($"[assembly: global::Headless.Hosting.ModuleFact(\"request-sent\", typeof(global::{request}))]");
    }

    [Theory]
    [InlineData("public Task<int> Go(Order order) => Ok(order);", 1)]
    [InlineData("public Task<int> Go(Order order) => this.NoContent(order);", 1)]
    [InlineData("public Task<int> Go(Order order) => base.Ok(order, default);", 1)]
    [InlineData("public Task<int> Go(Order order) => Results.Ok(order);", 0)]
    public void should_state_what_a_controller_sends_through_its_base(string method, int count)
    {
        _Facts(
                $"public sealed class Orders : Controller {{ {method} }} public static class Results {{ public static Task<int> Ok(object value) => Task.FromResult(1); }}",
                "request-sent"
            )
            .Should()
            .HaveCount(count);
    }

    [Theory]
    [InlineData("static async Task Go(ISender sender) => await sender.Send(new Hidden());")]
    [InlineData("static async Task Go<T>(ISender sender) => await sender.Send(new Page<T>(1));")]
    [InlineData("static void Go(object routes) => routes.MapPostRequest<string, int>(\"/orders\");")]
    [InlineData(
        "static void Go(object routes) => Send(\"text\", () => { }, routes); static void Send(string a, Action b, object c) { }"
    )]
    public void should_state_nothing_about_a_type_that_another_file_cannot_name(string method)
    {
        _Facts($"file static class Sender {{ {method} }}", "request-sent").Should().BeEmpty();
    }

    [Theory]
    [InlineData(
        "static void Go(IRuntimeSubscriber bus, Topic<Placed> topic) => bus.SubscribeAsync(topic, null!);",
        "Placed"
    )]
    [InlineData("static void Go(IRuntimeSubscriber bus) => bus.SubscribeAsync(Topics.Placed, null!);", "Placed")]
    [InlineData(
        "static void Go(IRuntimeSubscriber bus, Topic<Placed[]> topic) => bus.SubscribeAsync(topic, null!);",
        "Placed[]"
    )]
    [InlineData(
        "static void Go<T>(IRuntimeSubscriber bus, Topic<T> topic) where T : class => bus.SubscribeAsync(topic, null!);",
        "Headless.Messaging.Topic<>"
    )]
    [InlineData(
        "static void Go<T>(IRuntimeSubscriber bus, Topic<Page<T[]>> topic) => bus.SubscribeAsync(topic, null!);",
        "Headless.Messaging.Topic<>"
    )]
    public void should_state_the_message_that_a_place_subscribes_to(string method, string message)
    {
        _Facts(_Subscriber + $"public static class Listener {{ {method} }}", "message-subscribed")
            .Should()
            .Equal(
                $"[assembly: global::Headless.Hosting.ModuleFact(\"message-subscribed\", typeof(global::{message}))]"
            );
    }

    [Theory]
    [InlineData(
        "services.ConfigureMessaging(messaging => messaging.Message(Topics.Placed, MessageLanes.Bus));",
        "Placed"
    )]
    [InlineData(
        "services.ConfigureMessaging(messaging => messaging.Message(SignalTopic.FromRuntimeName<Placed>(Environment.MachineName), MessageLanes.Bus));",
        "Placed"
    )]
    public void should_state_the_message_that_a_place_declares_by_hand(string statement, string message)
    {
        _Facts(
                _Subscriber
                    + $"public static class Setup {{ static void Go(IServiceCollection services) {{ {statement} }} }}",
                "message-declared"
            )
            .Should()
            .Equal($"[assembly: global::Headless.Hosting.ModuleFact(\"message-declared\", typeof(global::{message}))]");
    }

    [Theory]
    [InlineData(
        "static void Go(Feed feed) => feed.SubscribeAsync(\"placed\"); public sealed class Feed { public void SubscribeAsync(string name) { } }"
    )]
    [InlineData(
        "static void Go(Dialog dialog) => dialog.Message(1); public sealed class Dialog { public void Message(int id) { } }"
    )]
    public void should_read_no_topic_in_a_call_that_takes_none(string method)
    {
        var source = $"public static class Other {{ {method} }}";

        _Facts(source, "message-subscribed").Concat(_Facts(source, "message-declared")).Should().BeEmpty();
    }

    [Fact]
    public void should_leave_out_a_request_that_the_project_handles_itself()
    {
        var source =
            "public static class Sender { static async Task Go(ISender sender) => await sender.Send(new Order(1)); }"
            + HostTestProjects.Handler("Order");

        _Facts(source, "request-sent").Should().BeEmpty();
    }

    [Theory]
    [InlineData("services.AddRequestHandler<Order, Generic<int>>();", "Order")]
    [InlineData("services.AddRequestHandler<Page<int>, int, Pages<int>>();", "Page<int>")]
    // A send looks for what AddRequestHandler registered, and never for a plain registration.
    [InlineData("services.AddTransient<IRequestHandler<Order>, Generic<int>>();", null)]
    [InlineData("services.AddTransient(typeof(IRequestHandler<Order>), typeof(Generic<int>));", null)]
    [InlineData("services.AddTransient(typeof(IRequestHandler<,>), typeof(Pages<>));", null)]
    public void should_state_a_handler_that_the_project_registers_by_hand(string statement, string? request)
    {
        var source = $$"""
            public static class Setup
            {
                static void Add(IServiceCollection services) { {{statement}} }
            }
            public sealed class Generic<T> : IRequestHandler<Order>
            {
                public ValueTask Handle(Order request, CancellationToken cancellationToken) => default;
            }
            public sealed class Pages<T> : IRequestHandler<Page<T>, T>
            {
                public ValueTask<T> Handle(Page<T> request, CancellationToken cancellationToken) => default;
            }
            """;

        _Facts(source, "request-handled")
            .Should()
            .Equal(
                request is null
                    ? []
                    :
                    [
                        $"[assembly: global::Headless.Hosting.ModuleFact(\"request-handled\", typeof(global::{request}))]",
                    ]
            );
    }

    [Theory]
    [InlineData("services.AddModules<Shop.Orders.AppModule, Shop.Billing.AppModule>();", "Shop.Billing", "Shop.Orders")]
    [InlineData("AddModules<Shop.Orders.AppModule, int>(services);", "Shop.Orders")]
    [InlineData("services?.AddModules<int, Shop.Orders.AppModule>();", "Shop.Orders")]
    [InlineData("Run(services.AddFeature<Shop.Orders.AppModule>);", "Shop.Orders")]
    [InlineData("Run(AddFeature<Shop.Orders.AppModule>);", "Shop.Orders")]
    [InlineData("Run(() => { Cache<Shop.Orders.AppModule>.Clear(); });")]
    [InlineData("Cache<Shop.Orders.AppModule>? cache = null; _ = cache;")]
    [InlineData("_ = new Cache<Shop.Orders.AppModule>();")]
    [InlineData("_ = typeof(Cache<Shop.Orders.AppModule>);")]
    public void should_state_each_module_that_a_generic_call_names(string statement, params string[] projects)
    {
        var source = $$"""
            public static class Setup
            {
                static void Add(IServiceCollection services) { {{statement}} }
                static void AddModules<T1, T2>(this IServiceCollection services) { }
                static void AddFeature<T>(this IServiceCollection services) { }
                static void AddFeature<T>() { }
                static void Run(Action action) { }
            }
            public sealed class Reports : Cache<Shop.Orders.AppModule>;
            public class Cache<T> { public static void Clear() { } }
            """;

        _Facts(source, "module-added", _Module("Shop.Orders"), _Module("Shop.Billing"))
            .Should()
            .Equal(
                projects.Select(project =>
                    $"[assembly: global::Headless.Hosting.ModuleFact(\"module-added\", typeof(global::{project}.AppModule))]"
                )
            );
    }

    [Fact]
    public void should_state_only_uses_when_the_project_turned_its_module_off()
    {
        // given a handler, a job, and a class that a rule reports, all of which the project registers by hand
        const string source = """
            public static class Setup
            {
                static void Add(IServiceCollection services) => services.AddModule<Shop.Orders.AppModule>();
                static async Task Go(ISender sender) => await sender.Send(new Page<int>(1));
            }
            public sealed class OrderHandler : IRequestHandler<Order>
            {
                public ValueTask Handle(Order request, CancellationToken cancellationToken) => default;
            }
            [Job("shop.nothing")] public sealed class NotAJob;
            """;
        var orders = HostTestProjects.Library(
            "Shop.Orders",
            "namespace Shop.Orders; public sealed record Place : IRequest;" + HostTestProjects.Handler("Place")
        );

        // when
        var driver = HostTestProjects.Drive(
            HostTestProjects.Compile("Shop.App", _Requests + source, [orders], OutputKind.DynamicallyLinkedLibrary),
            out var output,
            property: "false"
        );

        // then
        driver.GetRunResult().Diagnostics.Should().BeEmpty();
        GeneratorTestHelper.Errors(output.GetDiagnostics(AbortToken)).Should().BeEmpty();
        GeneratorTestHelper.HintNames(driver).Should().Equal("AppModule.Facts.g.cs");
        GeneratorTestHelper
            .Source(driver, "AppModule.Facts.g.cs")
            .Split('\n')
            .Where(line => line.StartsWith("[assembly:", StringComparison.Ordinal))
            .Should()
            .Equal(
                "[assembly: global::Headless.Hosting.ModuleManifest(1)]",
                "[assembly: global::Headless.Hosting.ModuleFact(\"module-added\", typeof(global::Shop.Orders.AppModule))]",
                "[assembly: global::Headless.Hosting.ModuleFact(\"request-handled\", typeof(global::Order))]",
                "[assembly: global::Headless.Hosting.ModuleFact(\"request-sent\", typeof(global::Page<int>))]"
            );
    }

    private static MetadataReference _Module(string project) =>
        HostTestProjects.Library(
            project,
            $"namespace {project}; public sealed record Place : IRequest;" + HostTestProjects.Handler("Place")
        );

    private static IEnumerable<string> _Facts(string source, string kind, params MetadataReference[] references)
    {
        var driver = HostTestProjects.Drive(
            HostTestProjects.Compile("Shop.App", _Requests + source, references, OutputKind.DynamicallyLinkedLibrary),
            out var output
        );
        GeneratorTestHelper.Errors(output.GetDiagnostics()).Should().BeEmpty();

        return GeneratorTestHelper.HintNames(driver).Contains("AppModule.Facts.g.cs", StringComparer.Ordinal)
            ? GeneratorTestHelper.Facts(driver, kind)
            : [];
    }
}
