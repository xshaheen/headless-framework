// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Primitives;
using Headless.Testing.Tests;
using Microsoft.CodeAnalysis;

namespace Tests;

/// <summary>
/// Covers what the projects of a host say about topics together: two topics for one message (HA033), and a consumer
/// whose message has no topic (HA035).
/// </summary>
public sealed class HostTopicCheckTests : TestBase
{
    private const string _Add = """
        IServiceCollection services = new ServiceCollection();
        services.AddModule<Shop.One.AppModule>().AddModule<Shop.Two.AppModule>();

        """;

    private const string _Placed =
        "public static class OrderTopics { public static readonly CommittedTopic<Placed> Placed = new(\"orders.placed\"); }";

    private const string _Job = """
        [Job("clean")]
        public sealed class Clean : IJob
        {
            public ValueTask<Result> ExecuteAsync(JobContext context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
        }
        """;

    // A project without a module of its own, so that a test decides who states the topic.
    private static readonly MetadataReference _Contracts = HostTestProjects.Library(
        "Shop.Contracts",
        """
        namespace Shop.Contracts;
        public sealed record Placed(int Id);
        public sealed record Quote(int Id);
        public sealed record Wrapper<T>(T Value);
        public static class @event { public sealed record Raised(int Id); }
        """
    );

    // Only a host that references the package registers topics and runs consumers.
    private static readonly MetadataReference _Messaging = HostTestProjects.Library(
        "Headless.Messaging",
        "public static class Setup;",
        module: ""
    );

    private static string _Consumer(string message = "Placed", string name = "Mail") => $$"""
        [BusConsumer("orders.{{name}}")]
        public sealed class {{name}} : IConsume<{{message}}>
        {
            public ValueTask<Result> ConsumeAsync(ConsumeContext<{{message}}> context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
        }
        """;

    private const string _Responder = """
        [QueueConsumer("orders.desk")]
        public sealed class Desk : IRespond<Placed, Quote>
        {
            public ValueTask<Result<Quote>> RespondAsync(ConsumeContext<Placed> context, CancellationToken cancellationToken) => default;
        }
        """;

    private const string _BatchConsumer = """
        [BusConsumer("orders.batch")]
        public sealed class Batch : IConsumeBatch<Placed>
        {
            public ValueTask<Result> ConsumeAsync(ConsumeBatchContext<Placed> context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
        }
        """;

    [Theory]
    [InlineData(
        _Placed,
        "public static class SalesTopics { public static readonly CommittedTopic<Placed> Placed = new(\"sales.placed\"); }"
    )]
    [InlineData(null, _Job)]
    public void should_warn_and_not_fail_the_build(string? one, string two)
    {
        var driver = HostTestProjects.Drive(
            HostTestProjects.Compile(
                "Shop.Host",
                _Add,
                _References(one ?? _Consumer(), two),
                OutputKind.ConsoleApplication
            ),
            out _
        );

        driver
            .GetRunResult()
            .Diagnostics.Should()
            .ContainSingle()
            .Which.Severity.Should()
            .Be(DiagnosticSeverity.Warning);
    }

    #region Two topics (HA033)

    [Theory]
    [InlineData(
        "CommittedTopic<Placed>",
        "sales.placed",
        "the CommittedTopic 'Shop.Two.SalesTopics.Placed' with the name 'sales.placed'"
    )]
    [InlineData(
        "SignalTopic<Placed>",
        "orders.placed",
        "the SignalTopic 'Shop.Two.SalesTopics.Placed' with the name 'orders.placed'"
    )]
    public void should_report_two_different_topics_for_one_message(string type, string name, string second)
    {
        var two = $"public static class SalesTopics {{ public static readonly {type} Placed = new(\"{name}\"); }}";

        _Host(_Add, _Placed + _Consumer(), two)
            .Should()
            .Equal(
                "HA033: The message 'Shop.Contracts.Placed' has two topics in this host, so the application does not start: the CommittedTopic 'Shop.One.OrderTopics.Placed' with the name 'orders.placed' in project 'Shop.One' and "
                    + second
                    + " in project 'Shop.Two'; keep one, in the project that owns the message, and use it in both projects; if the host never adds both modules at once, add [assembly: Headless.Hosting.HostCheckExemption(\"HA033\", typeof(Shop.Contracts.Placed), \"why this is deliberate\")]"
            );
    }

    [Fact]
    public void should_accept_two_equal_topics_because_the_start_does()
    {
        const string two =
            "public static class SalesTopics { public static readonly CommittedTopic<Placed> Placed = new(\"orders.placed\"); }";

        _Host(_Add, _Placed + _Consumer(), two).Should().BeEmpty();
    }

    [Fact]
    public void should_not_compare_the_topics_of_a_host_without_messaging()
    {
        const string two =
            "public static class SalesTopics { public static readonly CommittedTopic<Placed> Placed = new(\"sales.placed\"); }";

        _Host(_Add, _Placed + _Job, two + _Consumer("Quote"), hasMessaging: false).Should().BeEmpty();
    }

    #endregion

    #region A consumer without a topic (HA035)

    public static TheoryData<string> Consumers =>
        [_Consumer(), _Consumer().Replace("Bus", "Queue", StringComparison.Ordinal), _Responder, _BatchConsumer];

    [Theory]
    [MemberData(nameof(Consumers))]
    public void should_accept_a_consumer_whose_topic_another_project_declares(string consumer)
    {
        _Host(_Add, _Placed, consumer).Should().BeEmpty();
    }

    [Fact]
    public void should_accept_a_consumer_of_a_topic_that_an_installed_library_declares()
    {
        // given a package that adds its own internal module, and publishes what an application may listen to
        var package = HostTestProjects.Library(
            "Headless.Sample",
            """
            namespace Headless.Sample;
            public sealed record Changed(int Id);
            public static class SampleTopics { public static readonly SignalTopic<Changed> Changed = new("sample.changed"); }
            public static class SetupSample { public static void AddSample(this IServiceCollection services) => services.AddModule<AppModule>(); }
            """,
            module: "internal"
        );

        _Host(_Add, _Placed + _Consumer(), _Consumer("Headless.Sample.Changed", "Cache"), more: package)
            .Should()
            .BeEmpty();
    }

    [Fact]
    public void should_accept_a_topic_that_no_project_consumes()
    {
        _Host(_Add, _Placed, _Job).Should().BeEmpty();
    }

    [Fact]
    public void should_report_a_consumer_whose_message_has_no_topic()
    {
        _Host(_Add, _Consumer(), _Consumer(name: "Letter"))
            .Should()
            .Equal(
                "HA035: No project that this host references declares a topic for the message 'Shop.Contracts.Placed', so the application does not start, because 'Shop.One.Mail' in project 'Shop.One' and 'Shop.Two.Letter' in project 'Shop.Two' cannot know the name to subscribe to; declare one in the project that owns the type, or in the consumer's project with the publisher's name when another service publishes it: public static readonly CommittedTopic<Placed> Placed = new(\"the.name\"); if the host names the message in a way that this build cannot see, add [assembly: Headless.Hosting.HostCheckExemption(\"HA035\", typeof(Shop.Contracts.Placed), \"why this is deliberate\")]"
            );
    }

    [Theory]
    [InlineData("Placed[]", "CommittedTopic<Placed[]> Placed")]
    [InlineData("Wrapper<Placed>", "CommittedTopic<Wrapper<Placed>> Wrapper")]
    [InlineData("Wrapper<@event.Raised>", "CommittedTopic<Wrapper<Raised>> Wrapper")]
    public void should_name_the_same_line_as_the_start_for_a_message_with_other_types_in_it(
        string message,
        string expected
    )
    {
        _Host(_Add, _Consumer(message), _Job)
            .Should()
            .ContainSingle()
            .Which.Should()
            .StartWith("HA035:")
            .And.Contain($"public static readonly {expected} = new(\"the.name\");");
    }

    [Fact]
    public void should_report_a_responder_whose_request_has_no_topic()
    {
        _Host(_Add, _Responder, _Job).Should().ContainSingle().Which.Should().Contain("'Shop.One.Desk' in project");
    }

    [Theory]
    [InlineData(
        "services.ConfigureMessaging(messaging => messaging.Message(SignalTopic.FromRuntimeName<Shop.Contracts.Placed>(Environment.MachineName), MessageLanes.Bus));"
    )]
    [InlineData(
        "static void Name<T>(MessagingContributionBuilder messaging, Topic<T> topic) where T : class => messaging.Message(topic, MessageLanes.Bus);"
    )]
    public void should_accept_a_consumer_whose_topic_the_application_may_register_by_hand(string statement)
    {
        _Host(_Add + statement, _Consumer(), _Job).Should().BeEmpty();
    }

    [Fact]
    public void should_report_only_the_module_when_nobody_adds_the_one_that_has_the_topic()
    {
        _Host("new ServiceCollection().AddModule<Shop.Two.AppModule>();", _Placed, _Consumer())
            .Should()
            .ContainSingle()
            .Which.Should()
            .StartWith("HA021: Nobody adds the module 'Shop.One.AppModule', so this host does not know the topics");
    }

    [Fact]
    public void should_not_ask_for_a_topic_in_a_host_without_messaging()
    {
        _Host(_Add, _Consumer(), _Job, hasMessaging: false).Should().BeEmpty();
    }

    #endregion

    [Fact]
    public void should_exempt_one_message_from_one_check()
    {
        const string exemption =
            "[assembly: HostCheckExemption(\"HA035\", typeof(Shop.Contracts.Placed), \"It is known.\")]\n";

        _Host(exemption + _Add, _Consumer(), _Job).Should().BeEmpty();
    }

    private static IReadOnlyList<string> _Host(
        string source,
        string one,
        string two,
        bool hasMessaging = true,
        params MetadataReference[] more
    )
    {
        var references = _References(one, two, more);

        return HostTestProjects.Host(
            source,
            hasMessaging ? references : references.Where(reference => reference != _Messaging)
        );
    }

    private static MetadataReference[] _References(string one, string two, params MetadataReference[] more)
    {
        var first = _Project("Shop.One", one, _Contracts);

        return [_Contracts, _Messaging, first, _Project("Shop.Two", two, [_Contracts, first, .. more]), .. more];
    }

    private static MetadataReference _Project(string name, string source, params MetadataReference[] references) =>
        HostTestProjects.Library(name, $"using Shop.Contracts;\nnamespace {name};\n{source}", references);
}
