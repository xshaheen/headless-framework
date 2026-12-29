// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.RegularExpressions;
using Headless.Testing.Tests;
using Microsoft.CodeAnalysis;

namespace Tests;

public sealed partial class DomainEventHandlerSectionTests : TestBase
{
    // Event types and a valid handler for the sources, to prove that an error does not stop the others.
    private const string _Common = """
        public sealed record Placed;
        public sealed record Paid;
        public sealed record Valid;
        public sealed class Order;
        public sealed class ValidHandler : IDomainEventHandler<Valid>
        {
            public ValueTask HandleAsync(EventContext<Valid> context, CancellationToken ct) => default;
        }
        """;

    private const string _ValidCall = "<global::Shop.Valid, global::Shop.ValidHandler>(services)";
    private const string _SaverCall = "<global::Shop.Placed, global::Shop.Saver>(services)";

    [Theory]
    [InlineData("public sealed class Saver : IDomainEventHandler<Placed> { @Placed }", _SaverCall)]
    [InlineData("internal sealed class Saver : IDomainEventHandler<Placed> { @Placed }", _SaverCall)]
    [InlineData("public sealed record Saver : IDomainEventHandler<Placed> { @Placed }", _SaverCall)]
    [InlineData(
        "public static class Feature { internal sealed class Saver : IDomainEventHandler<Placed> { @Placed } }",
        "<global::Shop.Placed, global::Shop.Feature.Saver>(services)"
    )]
    [InlineData(
        "public abstract class Base<T> : IDomainEventHandler<T> where T : class { @T } public sealed class Saver : Base<Placed>;",
        _SaverCall
    )]
    // A generic class that another handler derives from is a base, abstract or not.
    [InlineData(
        "public class Base<T> : IDomainEventHandler<EntityCreatedEventData<T>> { @Created<T> } public sealed class Saver : Base<Order>;",
        "<global::Headless.Domain.EntityCreatedEventData<global::Shop.Order>, global::Shop.Saver>(services)"
    )]
    [InlineData(
        "public interface ISaver : IDomainEventHandler<Placed>; public sealed class Saver : ISaver { @Placed }",
        _SaverCall
    )]
    [InlineData(
        "public sealed class EventLog<T> : IDomainEventHandler<T> where T : class { @T }",
        "(services, typeof(global::Shop.EventLog<>))"
    )]
    [InlineData(
        "public static class Feature { internal sealed class EventLog<T> : IDomainEventHandler<T> where T : class { @T } }",
        "(services, typeof(global::Shop.Feature.EventLog<>))"
    )]
    public void should_register_every_shape_a_handler_can_have(string declaration, string call)
    {
        var driver = _Run(declaration, out var compilation);

        GeneratorTestHelper.Errors(compilation).Should().BeEmpty();
        _Registered(driver).Should().BeEquivalentTo(call, _ValidCall);
    }

    [Fact]
    public void should_register_every_handler_of_one_event()
    {
        var driver = _Run(
            "public sealed class B : IDomainEventHandler<Placed> { @Placed } public sealed class A : IDomainEventHandler<Placed> { @Placed }",
            out var compilation
        );

        GeneratorTestHelper.Errors(compilation).Should().BeEmpty();
        _Registered(driver)
            .Should()
            .Equal(
                "<global::Shop.Placed, global::Shop.A>(services)",
                "<global::Shop.Placed, global::Shop.B>(services)",
                _ValidCall
            );
    }

    [Fact]
    public void should_emit_nothing_when_the_only_handler_is_a_base_class()
    {
        var driver = GeneratorTestHelper.Run(
            """
            using System.Threading;
            using System.Threading.Tasks;
            using Headless.Domain;

            namespace Shop;

            public abstract class Base<T> : IDomainEventHandler<T> where T : class
            {
                public abstract ValueTask HandleAsync(EventContext<T> context, CancellationToken cancellationToken);
            }
            """,
            out var compilation
        );

        GeneratorTestHelper.Errors(compilation).Should().BeEmpty();
        GeneratorTestHelper.HintNames(driver).Should().Equal("AppModule.g.cs");
    }

    [Theory]
    [InlineData(
        "public sealed class Saver<T> : IDomainEventHandler<Placed> { @Placed }",
        "HA014 Saver: The generic domain event handler 'Shop.Saver<T>' cannot be registered, because generated code has no type arguments for it;"
    )]
    [InlineData(
        "public sealed class Saver<T> : IDomainEventHandler<EntityCreatedEventData<T>> { @Created<T> }",
        "HA014 Saver: The generic domain event handler 'Shop.Saver<T>' cannot be registered, because generated code has no type arguments for it;"
    )]
    [InlineData(
        "public sealed class Saver<T, TOther> : IDomainEventHandler<T> where T : class { @T }",
        "HA014 Saver: The generic domain event handler 'Shop.Saver<T, TOther>' cannot be registered, because generated code"
    )]
    [InlineData(
        "public static class Feature<TOther> { public sealed class Saver<T> : IDomainEventHandler<T> where T : class { @T } }",
        "HA014 Saver: The generic domain event handler 'Shop.Feature<TOther>.Saver<T>' cannot be registered, because generated code"
    )]
    [InlineData(
        "public static class Feature<T> { public sealed class Saver : IDomainEventHandler<Placed> { @Placed } }",
        "HA014 Saver: The generic domain event handler 'Shop.Feature<T>.Saver' cannot be registered, because generated code"
    )]
    [InlineData(
        "public static class Feature { private sealed class Saver : IDomainEventHandler<Placed> { @Placed } }",
        "HA015 Saver: The domain event handler 'Shop.Feature.Saver' cannot be registered by generated code, which cannot name 'Shop.Feature.Saver'"
    )]
    [InlineData(
        "file sealed class Saver : IDomainEventHandler<Placed> { @Placed }",
        "HA015 Saver: The domain event handler 'Shop.Saver' cannot be registered by generated code, which cannot name 'Shop.Saver'"
    )]
    [InlineData(
        "public static class Feature { private sealed class Saver<T> : IDomainEventHandler<T> where T : class { @T } }",
        "HA015 Saver: The domain event handler 'Shop.Feature.Saver<T>' cannot be registered by generated code"
    )]
    // Nobody can change EntityCreatedEventData, so the message names the type inside it.
    [InlineData(
        "public static class Feature { private sealed class Hidden; internal sealed class Saver : IDomainEventHandler<EntityCreatedEventData<Hidden>> { ValueTask IDomainEventHandler<EntityCreatedEventData<Hidden>>.HandleAsync(EventContext<EntityCreatedEventData<Hidden>> context, CancellationToken ct) => default; } }",
        "HA015 Saver: The domain event handler 'Shop.Feature.Saver' cannot be registered by generated code, which cannot name 'Shop.Feature.Hidden'"
    )]
    // A type nested in a generic one is as hidden as the argument of its container.
    [InlineData(
        "public static class Outer<T> { public sealed record Inner; } public static class Feature { private sealed class Hidden; internal sealed class Saver : IDomainEventHandler<Outer<Hidden>.Inner> { ValueTask IDomainEventHandler<Outer<Hidden>.Inner>.HandleAsync(EventContext<Outer<Hidden>.Inner> context, CancellationToken ct) => default; } }",
        "HA015 Saver: The domain event handler 'Shop.Feature.Saver' cannot be registered by generated code, which cannot name 'Shop.Feature.Hidden'"
    )]
    [InlineData(
        "public struct Saver : IDomainEventHandler<Placed> { @Placed }",
        "HA016 Saver: The domain event handler 'Shop.Saver' cannot be registered, because 'Shop.Saver' is a struct"
    )]
    [InlineData(
        "public readonly record struct Point; public sealed class Saver : IDomainEventHandler<Point> { @Point }",
        "HA016 Saver: The domain event handler 'Shop.Saver' cannot be registered, because 'Shop.Point' is a struct"
    )]
    [InlineData(
        "public abstract record Happened; public sealed class Saver : IDomainEventHandler<Happened> { @Happened }",
        "HA017 Saver: The domain event handler 'Shop.Saver' never runs, because an event reaches only the handlers of its exact type, and no event is exactly 'Shop.Happened';"
    )]
    [InlineData(
        "public interface IHappened; public sealed class Saver : IDomainEventHandler<IHappened> { @IHappened }",
        "HA017 Saver: The domain event handler 'Shop.Saver' never runs, because an event reaches only the handlers of its exact type, and no event is exactly 'Shop.IHappened';"
    )]
    [InlineData(
        "public sealed class Saver : IDomainEventHandler<EntityEventData<Order>> { @EntityEventData<Order> }",
        "HA017 Saver: The domain event handler 'Shop.Saver' never runs, because an event reaches only the handlers of its exact type, and no event is exactly 'Headless.Domain.EntityEventData<Shop.Order>';"
    )]
    [InlineData(
        "public sealed class Saver : IDomainEventHandler<object> { @object }",
        "HA017 Saver: The domain event handler 'Shop.Saver' never runs, because an event reaches only the handlers of its exact type, and no event is exactly 'object';"
    )]
    // No registration by hand makes this decorator run either.
    [InlineData(
        "public interface IHappened; public sealed class Saver(IDomainEventHandler<IHappened> inner) : IDomainEventHandler<IHappened> { @IHappened }",
        "HA017 Saver: The domain event handler 'Shop.Saver' never runs, because an event reaches only the handlers of its exact type, and no event is exactly 'Shop.IHappened';"
    )]
    public void should_report_a_handler_that_would_not_run(string declaration, string message)
    {
        var driver = _Run(declaration, out _);

        _Reported(driver).Should().ContainSingle().Which.Should().StartWith(message);
        _Registered(driver).Should().Equal(_ValidCall);
    }

    [Theory]
    [InlineData(
        "public sealed class Saver(IDomainEventHandler<Placed> inner) : IDomainEventHandler<Placed> { @Placed }",
        "Shop.Saver",
        "Shop.Placed"
    )]
    [InlineData(
        "public sealed class Saver<T>(IDomainEventHandler<T> inner) : IDomainEventHandler<T> where T : class { @T }",
        "Shop.Saver<T>",
        "T"
    )]
    // Registered by hand, so it need not be visible to generated code.
    [InlineData(
        "file sealed class Saver(IDomainEventHandler<Placed> inner) : IDomainEventHandler<Placed> { @Placed }",
        "Shop.Saver",
        "Shop.Placed"
    )]
    [InlineData(
        "public struct Saver(IDomainEventHandler<Placed> inner) : IDomainEventHandler<Placed> { @Placed }",
        "Shop.Saver",
        "Shop.Placed"
    )]
    // A composite takes every handler of the event, itself included.
    [InlineData(
        "public sealed class Saver(System.Collections.Generic.IEnumerable<IDomainEventHandler<Placed>> all) : IDomainEventHandler<Placed> { @Placed }",
        "Shop.Saver",
        "Shop.Placed"
    )]
    [InlineData(
        "public sealed class Saver(params IDomainEventHandler<Placed>[] all) : IDomainEventHandler<Placed> { @Placed }",
        "Shop.Saver",
        "Shop.Placed"
    )]
    public void should_leave_out_a_class_that_takes_the_handler_it_implements_and_warn(
        string declaration,
        string handler,
        string payload
    )
    {
        var driver = _Run(declaration, out var compilation);

        _Reported(driver)
            .Should()
            .Equal(
                $"HA008 Saver: The domain event handler '{handler}' is left out of the module and does not run for '{payload}', because its constructor takes the IDomainEventHandler<{payload}> that it implements; if it wraps other handlers, register it by hand after the module with a factory that replaces them, such as services.TryDecorateWith<IDomainEventHandler<{payload}>>(...) of Headless.Hosting, and suppress this warning on the class; if it does not, take the parameter away"
            );
        driver.GetRunResult().Diagnostics.Single().Severity.Should().Be(DiagnosticSeverity.Warning);
        GeneratorTestHelper.Errors(compilation).Should().BeEmpty();
        _Registered(driver).Should().Equal(_ValidCall);
    }

    [Fact]
    public void should_register_a_class_that_takes_a_handler_of_another_event()
    {
        var driver = _Run(
            "public sealed class Saver(IDomainEventHandler<Valid> other) : IDomainEventHandler<Placed> { @Placed }",
            out var compilation
        );

        _Reported(driver).Should().BeEmpty();
        GeneratorTestHelper.Errors(compilation).Should().BeEmpty();
        _Registered(driver).Should().Equal(_SaverCall, _ValidCall);
    }

    [Fact]
    public void should_leave_out_only_the_event_whose_handler_the_class_takes()
    {
        var driver = _Run(
            "public sealed class Saver(IDomainEventHandler<Paid> inner) : IDomainEventHandler<Placed>, IDomainEventHandler<Paid> { @Placed @Paid }",
            out _
        );

        _Reported(driver)
            .Should()
            .ContainSingle()
            .Which.Should()
            .StartWith(
                "HA008 Saver: The domain event handler 'Shop.Saver' is left out of the module and does not run for 'Shop.Paid'"
            );
        _Registered(driver).Should().Equal(_SaverCall, _ValidCall);
    }

    [Fact]
    public void should_warn_about_the_derived_decorator_and_not_about_its_generic_base()
    {
        var driver = _Run(
            "public class Wrapper<T>(IDomainEventHandler<T> inner) : IDomainEventHandler<T> where T : class { @T } public sealed class Saver(IDomainEventHandler<Placed> inner) : Wrapper<Placed>(inner);",
            out _
        );

        _Reported(driver).Should().ContainSingle().Which.Should().StartWith("HA008 Saver");
        _Registered(driver).Should().Equal(_ValidCall);
    }

    [Fact]
    public void should_accept_a_suppression_on_the_class_that_is_left_out()
    {
        var driver = _Run(
            """
            #pragma warning disable HA008 // registered by hand
            public sealed class Saver(IDomainEventHandler<Placed> inner) : IDomainEventHandler<Placed> { @Placed }
            #pragma warning restore HA008
            """,
            out _
        );

        driver.GetRunResult().Diagnostics.Should().OnlyContain(diagnostic => diagnostic.IsSuppressed);
    }

    [Fact]
    public void should_report_a_handler_of_every_event_that_is_a_base_class_too()
    {
        // Registered, it would run beside Saver for the same event.
        var driver = _Run(
            "public class Base<T> : IDomainEventHandler<T> where T : class { @T } public sealed class Saver : Base<Placed>;",
            out _
        );

        _Reported(driver)
            .Should()
            .Equal(
                "HA014 Base: The generic domain event handler 'Shop.Base<T>' cannot be registered, because another handler derives from it, so it can be a base class or a handler of every event; make it abstract if it is only a base class, make it non-generic to handle one event, or give the class one type parameter T, implement IDomainEventHandler<T>, and derive nothing from it to handle every event"
            );
        _Registered(driver).Should().Equal(_SaverCall, _ValidCall);
    }

    [Fact]
    public void should_report_a_class_that_breaks_a_rule_about_itself_once()
    {
        var driver = _Run(
            "public struct Both : IDomainEventHandler<Placed>, IDomainEventHandler<Paid> { @Placed @Paid }",
            out _
        );

        _Reported(driver).Should().ContainSingle().Which.Should().StartWith("HA016 Both");
    }

    [Theory]
    [InlineData("public struct Saver : IDomainEventHandler<Placed> { @Placed }")]
    [InlineData("public sealed class Saver<T> : IDomainEventHandler<Placed> { @Placed }")]
    public void should_generate_the_module_when_every_handler_breaks_a_rule(string declaration)
    {
        // AddModule<AppModule>() must keep compiling, so that the rule is the only error to fix.
        var driver = _Run(declaration, out var compilation, common: "public sealed record Placed;");

        GeneratorTestHelper.HintNames(driver).Should().Contain("AppModule.g.cs");
        GeneratorTestHelper.Errors(compilation).Should().BeEmpty();
        _Registered(driver).Should().BeEmpty();
    }

    [Fact]
    public void should_generate_no_module_when_the_only_handler_is_a_decorator()
    {
        // Its author registers it by hand, so AddModule<AppModule>() would register nothing.
        var driver = _Run(
            "public sealed class Saver(IDomainEventHandler<Placed> inner) : IDomainEventHandler<Placed> { @Placed }",
            out var compilation,
            common: "public sealed record Placed;"
        );

        _Reported(driver).Should().ContainSingle().Which.Should().StartWith("HA008 Saver");
        GeneratorTestHelper.HintNames(driver).Should().Equal("AppModule.g.cs");
        GeneratorTestHelper.Errors(compilation).Should().BeEmpty();
    }

    [Fact]
    public void should_register_a_handler_whose_event_does_not_exist_so_that_the_compiler_names_it()
    {
        var driver = _Run("public sealed class Saver : IDomainEventHandler<Missing> { @Missing }", out var compilation);

        _Reported(driver).Should().BeEmpty();
        _Registered(driver).Should().Contain("<Missing, global::Shop.Saver>(services)");
        GeneratorTestHelper.Errors(compilation).Should().Contain(diagnostic => diagnostic.Id == "CS0246");
    }

    [Fact]
    public void should_register_a_handler_whose_constructor_dependency_does_not_exist()
    {
        var driver = _Run(
            "public sealed class Saver(IMissing missing) : IDomainEventHandler<Placed> { @Placed }",
            out _
        );

        _Reported(driver).Should().BeEmpty();
        _Registered(driver).Should().Contain(_SaverCall);
    }

    [Fact]
    public void should_report_ha015_for_cross_assembly_protected_internal_event()
    {
        var sharedCompilation = GeneratorTestHelper.CreateCompilation(
            "SharedContracts",
            [
                (
                    "Shared.cs",
                    """
                    namespace SharedContracts;

                    public class Outer
                    {
                        protected internal sealed record SecretEvent(int Id);
                    }
                    """
                ),
            ],
            module: ""
        );
        using var stream = new MemoryStream();
        sharedCompilation.Emit(stream, cancellationToken: AbortToken).Success.Should().BeTrue();
        var sharedReference = MetadataReference.CreateFromImage(stream.ToArray());

        var compilation = GeneratorTestHelper
            .CreateCompilation(
                "Orders.Api",
                [
                    (
                        "Orders.Api.cs",
                        """
                        using System.Threading;
                        using System.Threading.Tasks;
                        using Headless.Domain;
                        using SharedContracts;

                        namespace Shop;

                        public sealed class Derived : Outer
                        {
                            public sealed class EventHandler : IDomainEventHandler<SecretEvent>
                            {
                                ValueTask IDomainEventHandler<SecretEvent>.HandleAsync(
                                    EventContext<SecretEvent> context,
                                    CancellationToken ct
                                ) => default;
                            }
                        }
                        """
                    ),
                ]
            )
            .AddReferences(sharedReference);

        var driver = GeneratorTestHelper.Run(compilation, out var output);

        _Reported(driver).Should().ContainSingle().Which.Should().StartWith("HA015 EventHandler:");
        GeneratorTestHelper.Errors(output.GetDiagnostics(AbortToken)).Should().BeEmpty();
    }

    [Theory]
    [InlineData("public sealed class DynamicHandler : IDomainEventHandler<dynamic> { @dynamic }")]
    [InlineData(
        "public sealed class DynamicHandler(IDomainEventHandler<dynamic> inner) : IDomainEventHandler<dynamic> { @dynamic }"
    )]
    public void should_report_ha017_for_dynamic_domain_event_handler(string declaration)
    {
        var driver = _Run(declaration, out var compilation);

        _Reported(driver).Should().ContainSingle().Which.Should().StartWith("HA017 DynamicHandler:");
        _Registered(driver).Should().Equal(_ValidCall);
        compilation
            .Where(d =>
                d.Severity == DiagnosticSeverity.Error
                && d.Location.SourceTree?.FilePath.EndsWith(".g.cs", StringComparison.Ordinal) is true
            )
            .Should()
            .BeEmpty();
    }

    /// <summary>Compiles a source in which <c>@Event</c> stands for the method that handles the event.</summary>
    private static GeneratorDriver _Run(
        string declaration,
        out ImmutableArray<Diagnostic> compilation,
        string common = _Common
    ) =>
        GeneratorTestHelper.Run(
            $"""
            using System.Threading;
            using System.Threading.Tasks;
            using Headless.Domain;

            namespace Shop;

            {_Handles.Replace(
                declaration.Replace("@Created<", "@EntityCreatedEventData<", StringComparison.Ordinal),
                "public ValueTask HandleAsync(EventContext<${event}> context, CancellationToken ct) => default;"
            )}

            {common}
            """,
            out compilation
        );

    /// <summary>What follows the method name in every registration, in the order the module makes them.</summary>
    private static IEnumerable<string> _Registered(GeneratorDriver driver) =>
        _Registration
            .Matches(GeneratorTestHelper.Source(driver, "AppModule.DomainEventHandlers.g.cs"))
            .Select(match => match.Groups["call"].Value);

    /// <summary>Every rule reported: its ID, the source text it points at, and its message.</summary>
    private static IEnumerable<string> _Reported(GeneratorDriver driver) =>
        driver
            .GetRunResult()
            .Diagnostics.Select(diagnostic =>
                $"{diagnostic.Id} {_TextAt(diagnostic.Location)}: {diagnostic.GetMessage(CultureInfo.InvariantCulture)}"
            );

    private static string _TextAt(Location location) => location.SourceTree!.GetText().ToString(location.SourceSpan);

    [GeneratedRegex(
        @"global::Headless\.Domain\.SetupDomainEventDispatcher\.AddDomainEventHandler(?<call>.+);",
        RegexOptions.ExplicitCapture,
        matchTimeoutMilliseconds: 1000
    )]
    private static partial Regex _Registration { get; }

    [GeneratedRegex(@"@(?<event>\w+(<\w+>)?)", RegexOptions.ExplicitCapture, matchTimeoutMilliseconds: 1000)]
    private static partial Regex _Handles { get; }
}
