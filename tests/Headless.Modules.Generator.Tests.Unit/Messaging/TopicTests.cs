// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Testing.Tests;
using Microsoft.CodeAnalysis;

namespace Tests.Messaging;

/// <summary>
/// What the build does with a topic field: the module registers it, a fact states it for the host's build, and a field
/// that could never work fails at its declaration.
/// </summary>
public sealed class TopicTests : TestBase
{
    private const string _Usings = """
        using System.Threading;
        using System.Threading.Tasks;
        using Headless.Messaging;

        """;

    private const string _Contracts =
        _Usings
        + """
            namespace Sales.Contracts;

            public sealed record OrderPlaced(string Number);
            public sealed record PricesReloaded;

            public static class SalesTopics
            {
                public static readonly CommittedTopic<OrderPlaced> OrderPlaced = new("sales.order-placed", consumedElsewhere: true);
                public static readonly SignalTopic<PricesReloaded> PricesReloaded = new("sales.prices-reloaded");
            }
            """;

    [Fact]
    public void should_register_each_topic_of_a_project_that_only_declares_messages()
    {
        // when
        var generated = _GenerateClean(_Contracts);

        // then
        GeneratorTestHelper
            .RegistrationLines(generated)
            .Should()
            .Equal(
                "catalog.AddTopic(global::Sales.Contracts.SalesTopics.@OrderPlaced);",
                "catalog.AddTopic(global::Sales.Contracts.SalesTopics.@PricesReloaded);"
            );
    }

    [Fact]
    public void should_let_a_host_without_messaging_start_when_the_project_only_declares_topics()
    {
        // when
        var generated = _GenerateClean(_Contracts);

        // then
        generated.Should().Contain("messaging.AddModule<AppModule>()").And.NotContain("GeneratedConsumers.Record");
    }

    [Fact]
    public void should_state_the_holder_the_field_the_message_the_name_and_the_opt_out_of_each_topic()
    {
        // when
        var driver = GeneratorTestHelper.Run(_Contracts);

        // then
        Tests
            .GeneratorTestHelper.Source(driver, "AppModule.Facts.g.cs")
            .Should()
            .Contain(
                """ModuleFact("committed-topic", typeof(global::Sales.Contracts.SalesTopics), Identity = "sales.order-placed", Related = typeof(global::Sales.Contracts.OrderPlaced), Member = "OrderPlaced", ConsumedElsewhere = true)]"""
            )
            .And.Contain(
                """ModuleFact("signal-topic", typeof(global::Sales.Contracts.SalesTopics), Identity = "sales.prices-reloaded", Related = typeof(global::Sales.Contracts.PricesReloaded), Member = "PricesReloaded")]"""
            );
    }

    [Theory]
    [InlineData("new CommittedTopic<OrderPlaced>(\"sales.order-placed\")")]
    [InlineData("new(name: \"sales.order-placed\")")]
    [InlineData("new(consumedElsewhere: false, name: \"sales.order-placed\")")]
    [InlineData("new(Names.OrderPlaced)")]
    [InlineData("new(\"sales.\" + \"order-placed\")")]
    public void should_read_the_name_however_the_constant_is_written(string creation)
    {
        // given
        var source =
            _Usings
            + $$"""
                namespace Sales;

                public sealed record OrderPlaced(string Number);

                internal static class Names
                {
                    public const string OrderPlaced = "sales.order-placed";
                }

                internal static class SalesTopics
                {
                    public static readonly CommittedTopic<OrderPlaced> OrderPlaced = {{creation}};
                }
                """;

        // when
        var driver = GeneratorTestHelper.Run(source, out var diagnostics);

        // then
        diagnostics.Should().NotContain(diagnostic => diagnostic.Severity >= DiagnosticSeverity.Warning);
        Tests
            .GeneratorTestHelper.Source(driver, "AppModule.Facts.g.cs")
            .Should()
            .Contain("Identity = \"sales.order-placed\"")
            .And.NotContain("ConsumedElsewhere");
    }

    [Theory]
    [InlineData("CommittedTopic<OrderPlaced>?", "new(\"sales.order-placed\")")]
    [InlineData("Topic<OrderPlaced>", "new CommittedTopic<OrderPlaced>(\"sales.order-placed\")")]
    [InlineData("Headless.Messaging.CommittedTopic<OrderPlaced>", "new(\"sales.order-placed\")")]
    [InlineData("global::Headless.Messaging.CommittedTopic<OrderPlaced>", "new(\"sales.order-placed\")")]
    [InlineData("PlacedTopic", "new(\"sales.order-placed\")")]
    [InlineData("SharedTopic", "new(\"sales.order-placed\")")]
    [InlineData("Topic<OrderPlaced>", "new SharedTopic(\"sales.order-placed\")")]
    [InlineData("CommittedTopic<OrderPlaced>", "(new(\"sales.order-placed\"))!")]
    [InlineData("Topic<OrderPlaced>", "(CommittedTopic<OrderPlaced>)new(\"sales.order-placed\")")]
    public void should_register_a_topic_however_the_type_of_its_field_is_written(string type, string creation)
    {
        // given an alias in the file of the field, and one that another file declares for the whole project
        const string aliases = "global using SharedTopic = Headless.Messaging.CommittedTopic<Sales.OrderPlaced>;";
        var source = $$"""
            #nullable enable
            using Headless.Messaging;
            using PlacedTopic = Headless.Messaging.CommittedTopic<Sales.OrderPlaced>;

            namespace Sales;

            public sealed record OrderPlaced(string Number);

            public static class SalesTopics
            {
                public static readonly {{type}} Placed = {{creation}};
            }
            """;

        // when
        var driver = Tests.GeneratorTestHelper.Run(
            Tests.GeneratorTestHelper.CreateCompilation("Sales", [("Aliases.cs", aliases), ("SalesTopics.cs", source)]),
            out _
        );

        // then
        GeneratorTestHelper
            .RegistrationLines(GeneratorTestHelper.Source(driver))
            .Should()
            .Equal("catalog.AddTopic(global::Sales.SalesTopics.@Placed);");
        Tests
            .GeneratorTestHelper.Source(driver, "AppModule.Facts.g.cs")
            .Should()
            .Contain("ModuleFact(\"committed-topic\"")
            .And.Contain("Identity = \"sales.order-placed\"");
    }

    [Fact]
    public void should_leave_out_a_topic_whose_name_exists_only_at_run_time()
    {
        // given
        const string source =
            _Usings
            + """
                namespace Sales;

                public sealed record OrderPlaced(string Number);

                public static class SalesTopics
                {
                    public static readonly SignalTopic<OrderPlaced> OrderPlaced = SignalTopic.FromRuntimeName<OrderPlaced>("sales.order-placed");
                }
                """;

        // when
        var driver = GeneratorTestHelper.Run(source, out var diagnostics);

        // then
        Tests.GeneratorTestHelper.Errors(diagnostics).Should().BeEmpty();
        Tests.GeneratorTestHelper.HintNames(driver).Should().Equal("AppModule.g.cs");
    }

    [Fact]
    public void should_leave_the_topics_of_another_project_to_its_own_module()
    {
        // given
        const string consumer =
            _Usings
            + """
                namespace Billing;

                [BusConsumer("billing.order-placed")]
                public sealed class OrderPlacedConsumer : IConsume<Sales.Contracts.OrderPlaced>
                {
                    public ValueTask ConsumeAsync(ConsumeContext<Sales.Contracts.OrderPlaced> context, CancellationToken cancellationToken) => default;
                }
                """;

        // when
        var driver = GeneratorTestHelper.Run(
            "Billing",
            consumer,
            [_Compile("Sales.Contracts", _Contracts)],
            out var diagnostics,
            out _
        );

        // then
        diagnostics.Should().NotContain(diagnostic => diagnostic.Severity >= DiagnosticSeverity.Warning);
        GeneratorTestHelper
            .RegistrationLines(GeneratorTestHelper.Source(driver))
            .Should()
            .ContainSingle()
            .Which.Should()
            .StartWith("catalog.AddBusConsumer<");
    }

    [Fact]
    public void should_not_give_a_project_a_module_only_because_a_reference_declares_topics()
    {
        // when
        var driver = GeneratorTestHelper.Run(
            "Billing",
            "namespace Billing; public sealed class Nothing;",
            [_Compile("Sales.Contracts", _Contracts)],
            out _,
            out _
        );

        // then
        Tests.GeneratorTestHelper.HintNames(driver).Should().Equal("AppModule.g.cs");
    }

    [Fact]
    public void should_report_two_topics_for_one_message_type()
    {
        // given
        const string source =
            _Usings
            + """
                namespace Sales;

                public sealed record OrderPlaced(string Number);

                public static class SalesTopics
                {
                    public static readonly CommittedTopic<OrderPlaced> Placed = new("sales.order-placed");
                }

                public static class LegacyTopics
                {
                    public static readonly SignalTopic<OrderPlaced> OrderPlaced = new("orders.placed");
                }
                """;

        // when
        var driver = GeneratorTestHelper.Run(source);

        // then
        var diagnostic = _Single(driver, "HA031");
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Error);
        diagnostic
            .GetMessage(CultureInfo.InvariantCulture)
            .Should()
            .Contain(
                "'Sales.OrderPlaced' has two topics, 'Sales.SalesTopics.Placed' and 'Sales.LegacyTopics.OrderPlaced'"
            );
        _Text(diagnostic).Should().Be("OrderPlaced");
    }

    [Theory]
    [InlineData("public interface IOrderEvent;", "IOrderEvent")]
    [InlineData("public abstract record OrderEvent;", "OrderEvent")]
    [InlineData("", "object")]
    [InlineData("", "dynamic")]
    public void should_report_a_topic_of_a_message_that_cannot_be_created(string declaration, string message)
    {
        // given
        var source =
            _Usings
            + $$"""
                namespace Sales;

                {{declaration}}

                public static class SalesTopics
                {
                    public static readonly CommittedTopic<{{message}}> Changed = new("sales.order-changed");
                }
                """;

        // when
        var driver = GeneratorTestHelper.Run(source, out var diagnostics);

        // then
        diagnostics
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Should()
            .ContainSingle("the rule is the only error to fix");
        _Single(driver, "HA030")
            .GetMessage(CultureInfo.InvariantCulture)
            .Should()
            .Contain(
                $"'SalesTopics.Changed' carries '{(declaration.Length > 0 ? "Sales." : "")}{message}', which is an interface, an abstract class, or object"
            );
    }

    [Theory]
    [InlineData(
        "public static class SalesTopics { private static readonly CommittedTopic<OrderPlaced> Placed = new(\"a\"); }",
        "the field or a class around it is private or protected; make both internal or public"
    )]
    [InlineData(
        "public static class Outer { private static class SalesTopics { public static readonly CommittedTopic<OrderPlaced> Placed = new(\"a\"); } }",
        "the field or a class around it is private or protected; make both internal or public"
    )]
    [InlineData(
        "file static class SalesTopics { public static readonly CommittedTopic<OrderPlaced> Placed = new(\"a\"); }",
        "'SalesTopics' is file-local; move the field to a class that is neither"
    )]
    [InlineData(
        "public static class SalesTopics<T> { public static readonly CommittedTopic<OrderPlaced> Placed = new(\"a\"); }",
        "'SalesTopics' is generic; move the field to a class that is neither"
    )]
    [InlineData(
        "public static class SalesTopics<T> where T : class { public static readonly CommittedTopic<T> Placed = new(\"a\"); }",
        "'SalesTopics' is generic; move the field to a class that is neither"
    )]
    [InlineData(
        "public static class SalesTopics { public static readonly object Placed = new CommittedTopic<OrderPlaced>(\"a\"); }",
        "the field has the type 'object', which hides the message; make it 'CommittedTopic<OrderPlaced>'"
    )]
    [InlineData(
        "public static class SalesTopics { public static readonly dynamic Placed = new SignalTopic<OrderPlaced>(\"a\"); }",
        "the field has the type 'dynamic', which hides the message; make it 'SignalTopic<OrderPlaced>'"
    )]
    public void should_report_a_topic_the_module_cannot_register(string holder, string reason)
    {
        // given
        var source = _Usings + "namespace Sales; public sealed record OrderPlaced(string Number); " + holder;

        // when
        var driver = GeneratorTestHelper.Run(source, out var diagnostics);

        // then
        Tests
            .GeneratorTestHelper.Errors(diagnostics)
            .Should()
            .ContainSingle("the generated module still compiles, so the rule is the only error to fix");
        _Single(driver, "HA032")
            .GetMessage(CultureInfo.InvariantCulture)
            .Should()
            .Be(
                $"The generated module cannot register the topic 'SalesTopics.Placed', so no consumer of its message would find the name: {reason}"
            );
    }

    [Fact]
    public void should_register_a_topic_of_an_array_message()
    {
        // given
        const string source =
            _Usings
            + """
                namespace Sales;

                public sealed record OrderPlaced(string Number);

                public static class SalesTopics
                {
                    public static readonly CommittedTopic<OrderPlaced[]> Batch = new("sales.orders-placed");
                }

                [BusConsumer("sales.orders-placed")]
                public sealed class OrdersPlacedConsumer : IConsume<OrderPlaced[]>
                {
                    public ValueTask ConsumeAsync(ConsumeContext<OrderPlaced[]> context, CancellationToken cancellationToken) => default;
                }
                """;

        // when
        var driver = GeneratorTestHelper.Run(source, out var diagnostics);

        // then
        diagnostics.Should().NotContain(diagnostic => diagnostic.Severity >= DiagnosticSeverity.Warning);
        GeneratorTestHelper
            .RegistrationLines(GeneratorTestHelper.Source(driver))
            .Should()
            .HaveCount(2)
            .And.Contain("catalog.AddTopic(global::Sales.SalesTopics.@Batch);");
        Tests
            .GeneratorTestHelper.Source(driver, "AppModule.Facts.g.cs")
            .Should()
            .Contain("Related = typeof(global::Sales.OrderPlaced[])");
    }

    [Fact]
    public void should_escape_a_field_that_is_named_like_a_keyword()
    {
        // given
        const string source =
            _Usings
            + """
                namespace Sales;

                public sealed record OrderPlaced(string Number);

                public static class SalesTopics
                {
                    public static readonly CommittedTopic<OrderPlaced> @event = new("sales.order-placed");
                }
                """;

        // when
        var generated = _GenerateClean(source);

        // then
        GeneratorTestHelper
            .RegistrationLines(generated)
            .Should()
            .Equal("catalog.AddTopic(global::Sales.SalesTopics.@event);");
    }

    private static MetadataReference _Compile(string assemblyName, string source)
    {
        GeneratorTestHelper.Run(assemblyName, source, [], out var diagnostics, out var output);
        diagnostics.Should().NotContain(diagnostic => diagnostic.Severity >= DiagnosticSeverity.Warning);

        using var image = new MemoryStream();
        output.Emit(image).Success.Should().BeTrue();

        return MetadataReference.CreateFromImage(image.ToArray());
    }

    private static string _GenerateClean(string source)
    {
        var driver = GeneratorTestHelper.Run(source, out var diagnostics);
        diagnostics.Should().NotContain(diagnostic => diagnostic.Severity >= DiagnosticSeverity.Warning);

        return GeneratorTestHelper.Source(driver);
    }

    private static Diagnostic _Single(GeneratorDriver driver, string id) =>
        GeneratorTestHelper.GeneratorDiagnostics(driver).Should().ContainSingle(x => x.Id == id).Which;

    private static string _Text(Diagnostic diagnostic) =>
        diagnostic.Location.SourceTree!.GetText().ToString(diagnostic.Location.SourceSpan);
}
