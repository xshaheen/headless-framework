// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.RegularExpressions;
using Headless.Testing.Tests;
using Microsoft.CodeAnalysis;

namespace Tests;

public sealed partial class RequestHandlerSectionTests : TestBase
{
    // Request types and a valid handler for the sources, to prove that an error does not stop the others.
    private const string _Common = """
        public sealed record Save : IRequest;
        public sealed record Find : IRequest<Result<int>>;
        public sealed record Valid : IRequest;
        public sealed class ValidHandler : IRequestHandler<Valid>
        {
            public ValueTask<Result> HandleAsync(Valid request, CancellationToken cancellationToken) => default;
        }
        """;

    private const string _HandleSave =
        "public ValueTask<Result> HandleAsync(Save request, CancellationToken ct) => default;";
    private const string _HandleFind =
        "public ValueTask<Result<int>> HandleAsync(Find request, CancellationToken ct) => default;";
    private const string _ValidCall =
        "global::Shop.Valid, global::Headless.Primitives.Result, global::Shop.ValidHandler";

    [Theory]
    [InlineData(
        "public sealed class Saver : IRequestHandler<Save> { @Save }",
        "global::Shop.Save, global::Headless.Primitives.Result, global::Shop.Saver"
    )]
    [InlineData(
        "internal sealed class Saver : IRequestHandler<Save> { @Save }",
        "global::Shop.Save, global::Headless.Primitives.Result, global::Shop.Saver"
    )]
    [InlineData(
        "public sealed record Saver : IRequestHandler<Save> { @Save }",
        "global::Shop.Save, global::Headless.Primitives.Result, global::Shop.Saver"
    )]
    [InlineData(
        "public sealed class Finder : IRequestHandler<Find, Result<int>> { @Find }",
        "global::Shop.Find, global::Headless.Primitives.Result<int>, global::Shop.Finder"
    )]
    [InlineData(
        "public static class Feature { internal sealed class Saver : IRequestHandler<Save> { @Save } }",
        "global::Shop.Save, global::Headless.Primitives.Result, global::Shop.Feature.Saver"
    )]
    [InlineData(
        "public abstract class Base<T> : IRequestHandler<T> where T : IRequest { public ValueTask<Result> HandleAsync(T request, CancellationToken ct) => default; } public sealed class Saver : Base<Save>;",
        "global::Shop.Save, global::Headless.Primitives.Result, global::Shop.Saver"
    )]
    // A generic class that another handler derives from is a base, abstract or not.
    [InlineData(
        "public class Base<T> : IRequestHandler<T> where T : IRequest { public ValueTask<Result> HandleAsync(T request, CancellationToken ct) => default; } public sealed class Saver : Base<Save>;",
        "global::Shop.Save, global::Headless.Primitives.Result, global::Shop.Saver"
    )]
    [InlineData(
        "public abstract class Base : IRequestHandler<Save> { @Save } public sealed class Saver : Base;",
        "global::Shop.Save, global::Headless.Primitives.Result, global::Shop.Saver"
    )]
    [InlineData(
        "public interface ISaver : IRequestHandler<Save>; public sealed class Saver : ISaver { @Save }",
        "global::Shop.Save, global::Headless.Primitives.Result, global::Shop.Saver"
    )]
    [InlineData(
        "public sealed record Page<T> : IRequest<Result<T[]>>; public sealed class Pager : IRequestHandler<Page<Save>, Result<Save[]>> { public ValueTask<Result<Save[]>> HandleAsync(Page<Save> request, CancellationToken ct) => default; }",
        "global::Shop.Page<global::Shop.Save>, global::Headless.Primitives.Result<global::Shop.Save[]>, global::Shop.Pager"
    )]
    public void should_register_every_shape_a_handler_can_have(string declaration, string arguments)
    {
        var driver = _Run(declaration, out var compilation);

        GeneratorTestHelper.Errors(compilation).Should().BeEmpty();
        _Registered(driver).Should().BeEquivalentTo(arguments, _ValidCall);
    }

    [Fact]
    public void should_register_a_class_that_handles_several_requests_once_for_each()
    {
        var driver = _Run(
            $"public sealed class Both : IRequestHandler<Save>, IRequestHandler<Find, Result<int>> {{ {_HandleSave} {_HandleFind} }}",
            out var compilation
        );

        GeneratorTestHelper.Errors(compilation).Should().BeEmpty();
        _Registered(driver)
            .Should()
            .Equal(
                "global::Shop.Find, global::Headless.Primitives.Result<int>, global::Shop.Both",
                "global::Shop.Save, global::Headless.Primitives.Result, global::Shop.Both",
                _ValidCall
            );
    }

    [Fact]
    public void should_register_one_handler_for_each_response_of_a_request()
    {
        // Two responses are two different sends, so this is no duplicate.
        var driver = _Run(
            """
            public sealed record Both : IRequest<Result<int>>, IRequest<Result<string>>;
            public sealed class Number : IRequestHandler<Both, Result<int>> { public ValueTask<Result<int>> HandleAsync(Both request, CancellationToken ct) => default; }
            public sealed class Text : IRequestHandler<Both, Result<string>> { public ValueTask<Result<string>> HandleAsync(Both request, CancellationToken ct) => default; }
            """,
            out var compilation
        );

        GeneratorTestHelper.Errors(compilation).Should().BeEmpty();
        _Registered(driver)
            .Should()
            .Equal(
                "global::Shop.Both, global::Headless.Primitives.Result<int>, global::Shop.Number",
                "global::Shop.Both, global::Headless.Primitives.Result<string>, global::Shop.Text",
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
            using Headless.Mediator;
            using Headless.Primitives;

            namespace Shop;

            public abstract class Base<T> : IRequestHandler<T> where T : IRequest
            {
                public abstract ValueTask<Result> HandleAsync(T request, CancellationToken ct);
            }
            """,
            out var compilation
        );

        GeneratorTestHelper.Errors(compilation).Should().BeEmpty();
        GeneratorTestHelper.HintNames(driver).Should().Equal("AppModule.g.cs");
    }

    [Fact]
    public void should_report_the_second_handler_of_a_request_and_name_the_first()
    {
        var driver = _Run(
            $$"""
            public sealed class First : IRequestHandler<Save> { {{_HandleSave}} }
            public sealed class Second : IRequestHandler<Save> { {{_HandleSave}} }
            public sealed class Third : IRequestHandler<Save> { {{_HandleSave}} }
            """,
            out _
        );

        _Reported(driver)
            .Should()
            .Equal(
                "HA003 Second: The request 'Shop.Save' already has the handler 'Shop.First' in this project, so 'Shop.Second' cannot handle it too; delete one of them, make it abstract if it is only a base class, or give it a request of its own",
                "HA003 Third: The request 'Shop.Save' already has the handler 'Shop.First' in this project, so 'Shop.Third' cannot handle it too; delete one of them, make it abstract if it is only a base class, or give it a request of its own"
            );
        _Registered(driver)
            .Should()
            .Equal("global::Shop.Save, global::Headless.Primitives.Result, global::Shop.First", _ValidCall);
    }

    [Fact]
    public void should_report_a_second_handler_whose_tuple_response_has_other_element_names()
    {
        // The names are no part of the type, so both handlers answer the same send.
        var driver = _Run(
            """
            public sealed record Size : IRequest<Result<(int Width, int Height)>>;
            public sealed class First : IRequestHandler<Size, Result<(int Width, int Height)>> { public ValueTask<Result<(int Width, int Height)>> HandleAsync(Size request, CancellationToken ct) => default; }
            public sealed class Second : IRequestHandler<Size, Result<(int X, int Y)>> { public ValueTask<Result<(int X, int Y)>> HandleAsync(Size request, CancellationToken ct) => default; }
            """,
            out var compilation
        );

        GeneratorTestHelper.Errors(compilation).Should().BeEmpty();
        _Reported(driver).Should().ContainSingle().Which.Should().StartWith("HA003 Second:");
        _Registered(driver)
            .Should()
            .Equal(
                "global::Shop.Size, global::Headless.Primitives.Result<global::System.ValueTuple<int, int>>, global::Shop.First",
                _ValidCall
            );
    }

    [Theory]
    [InlineData(
        "public sealed class Saver<T> : IRequestHandler<Save> { @Save }",
        "HA004 Saver: The request handler 'Shop.Saver<T>' is generic"
    )]
    [InlineData(
        "public sealed class Saver<T> : IRequestHandler<T> where T : IRequest { public ValueTask<Result> HandleAsync(T request, CancellationToken ct) => default; }",
        "HA004 Saver: The request handler 'Shop.Saver<T>' is generic"
    )]
    [InlineData(
        "public static class Feature<T> { public sealed class Saver : IRequestHandler<Save> { @Save } }",
        "HA004 Saver: The request handler 'Shop.Feature<T>.Saver' is generic or nested in a generic type"
    )]
    [InlineData(
        "public static class Feature { private sealed class Saver : IRequestHandler<Save> { @Save } }",
        "HA005 Saver: The request handler 'Shop.Feature.Saver' cannot be registered by generated code, which cannot name 'Shop.Feature.Saver'"
    )]
    [InlineData(
        "file sealed class Saver : IRequestHandler<Save> { @Save }",
        "HA005 Saver: The request handler 'Shop.Saver' cannot be registered by generated code, which cannot name 'Shop.Saver'"
    )]
    // The handler's own signature names its request, so an accessible class can do this only through explicit implementation.
    [InlineData(
        "public static partial class Feature { private sealed record Hidden : IRequest; internal sealed class Saver : IRequestHandler<Hidden> { ValueTask<Result> IRequestHandler<Hidden>.HandleAsync(Hidden request, CancellationToken ct) => default; } }",
        "HA005 Saver: The request handler 'Shop.Feature.Saver' cannot be registered by generated code, which cannot name 'Shop.Feature.Hidden'"
    )]
    [InlineData(
        "public static partial class Feature { private sealed record Hidden; private sealed record Ask : IRequest<Result<Hidden>>; internal sealed class Saver : IRequestHandler<Ask, Result<Hidden>> { ValueTask<Result<Hidden>> IRequestHandler<Ask, Result<Hidden>>.HandleAsync(Ask request, CancellationToken ct) => default; } }",
        "HA005 Saver: The request handler 'Shop.Feature.Saver' cannot be registered by generated code, which cannot name 'Shop.Feature.Ask'"
    )]
    // Nobody can change List, so the message names the type inside it.
    [InlineData(
        "public static partial class Feature { private sealed record Hidden; internal sealed record Ask : IRequest<Result<System.Collections.Generic.List<Hidden[]>>>; internal sealed class Saver : IRequestHandler<Ask, Result<System.Collections.Generic.List<Hidden[]>>> { ValueTask<Result<System.Collections.Generic.List<Hidden[]>>> IRequestHandler<Ask, Result<System.Collections.Generic.List<Hidden[]>>>.HandleAsync(Ask request, CancellationToken ct) => default; } }",
        "HA005 Saver: The request handler 'Shop.Feature.Saver' cannot be registered by generated code, which cannot name 'Shop.Feature.Hidden'"
    )]
    // A type nested in a generic one is as hidden as the argument of its container.
    [InlineData(
        "public static class Outer<T> { public sealed record Inner : IRequest; } public static partial class Feature { private sealed record Hidden; internal sealed class Saver : IRequestHandler<Outer<Hidden>.Inner> { ValueTask<Result> IRequestHandler<Outer<Hidden>.Inner>.HandleAsync(Outer<Hidden>.Inner request, CancellationToken ct) => default; } }",
        "HA005 Saver: The request handler 'Shop.Feature.Saver' cannot be registered by generated code, which cannot name 'Shop.Feature.Hidden'"
    )]
    [InlineData(
        "public struct Saver : IRequestHandler<Save> { @Save }",
        "HA006 Saver: The request handler 'Shop.Saver' cannot be registered, because 'Shop.Saver' is a struct"
    )]
    [InlineData(
        "public readonly record struct Point : IRequest<Result<int>>; public sealed class Saver : IRequestHandler<Point, Result<int>> { public ValueTask<Result<int>> HandleAsync(Point request, CancellationToken ct) => default; }",
        "HA006 Saver: The request handler 'Shop.Saver' cannot be registered, because 'Shop.Point' is a struct"
    )]
    public void should_report_a_handler_that_generated_code_cannot_register(string declaration, string message)
    {
        var driver = _Run(declaration, out _);

        _Reported(driver).Should().ContainSingle().Which.Should().StartWith(message);
        _Registered(driver).Should().Equal(_ValidCall);
    }

    [Fact]
    public void should_report_a_class_that_breaks_a_rule_about_itself_once()
    {
        var driver = _Run(
            $"public struct Both : IRequestHandler<Save>, IRequestHandler<Find, Result<int>> {{ {_HandleSave} {_HandleFind} }}",
            out _
        );

        _Reported(driver).Should().ContainSingle().Which.Should().StartWith("HA006 Both");
    }

    [Fact]
    public void should_generate_the_module_when_every_handler_breaks_a_rule()
    {
        // AddModule<AppModule>() must keep compiling, so that the rule is the only error to fix.
        var driver = GeneratorTestHelper.Run(
            $$"""
            using System.Threading;
            using System.Threading.Tasks;
            using Headless.Mediator;
            using Headless.Primitives;

            namespace Shop;

            public sealed record Save : IRequest;
            public struct Saver : IRequestHandler<Save> { {{_HandleSave}} }
            """,
            out _
        );

        GeneratorTestHelper.HintNames(driver).Should().Contain("AppModule.g.cs");
        _Registered(driver).Should().BeEmpty();
    }

    [Theory]
    [InlineData(
        "public sealed class Asker : IRequestHandler<Ask, Result<Missing>> { public ValueTask<Result<Missing>> HandleAsync(Ask request, CancellationToken ct) => default; } public sealed record Ask : IRequest<Result<Missing>>;",
        "global::Shop.Ask, global::Headless.Primitives.Result<Missing>, global::Shop.Asker"
    )]
    // The missing type is the argument of the type that contains the request, not of the request itself.
    [InlineData(
        "public static class Outer<T> { public sealed record Inner : IRequest; } public sealed class Asker : IRequestHandler<Outer<Missing>.Inner> { public ValueTask<Result> HandleAsync(Outer<Missing>.Inner request, CancellationToken ct) => default; }",
        "global::Shop.Outer<Missing>.Inner, global::Headless.Primitives.Result, global::Shop.Asker"
    )]
    public void should_register_a_handler_that_names_a_missing_type_so_that_the_compiler_reports_it(
        string declaration,
        string registration
    )
    {
        var driver = _Run(declaration, out var compilation);

        _Reported(driver).Should().BeEmpty();
        _Registered(driver).Should().Contain(registration);
        GeneratorTestHelper.Errors(compilation).Should().Contain(diagnostic => diagnostic.Id == "CS0246");
    }

    [Theory]
    [InlineData("IMissing")]
    [InlineData("Outer<IMissing>.Inner")]
    public void should_register_a_handler_whose_constructor_dependency_does_not_exist(string dependency)
    {
        var driver = _Run(
            $"public static class Outer<T> {{ public sealed class Inner; }} public sealed class Saver({dependency} missing) : IRequestHandler<Save> {{ {_HandleSave} }}",
            out _
        );

        _Reported(driver).Should().BeEmpty();
        _Registered(driver)
            .Should()
            .Contain("global::Shop.Save, global::Headless.Primitives.Result, global::Shop.Saver");
    }

    [Theory]
    // Another constraint than the interface has, which is how a behavior was narrowed to some requests before.
    [InlineData("where TRequest : IBaseRequest, IAudited", "CS0425")]
    [InlineData("where TRequest : IRequest<TResponse>", "CS0425")]
    [InlineData("where TRequest : IBaseRequest", null)]
    public void should_refuse_to_compile_a_behavior_that_narrows_the_requests_it_serves(
        string constraint,
        string? error
    )
    {
        _ = _Run(
            $$"""
            public interface IAudited;
            public sealed class Audit : IRequestBehavior
            {
                public ValueTask<TResponse> InvokeAsync<TRequest, TResponse>(
                    TRequest request, RequestNext<TRequest, TResponse> next, CancellationToken ct
                ) {{constraint}} where TResponse : IResultFactory<TResponse> => next.Invoke(request, ct);
            }
            """,
            out var compilation
        );

        GeneratorTestHelper
            .Errors(compilation)
            .Select(diagnostic => diagnostic.Id)
            .Distinct()
            .Should()
            .Equal(error is null ? [] : [error]);
    }

    [Fact]
    public void should_report_ha005_for_cross_assembly_protected_internal_request_and_response()
    {
        var sharedCompilation = GeneratorTestHelper.CreateCompilation(
            "SharedContracts",
            [
                (
                    "Shared.cs",
                    """
                    using Headless.Mediator;
                    using Headless.Primitives;

                    namespace SharedContracts;

                    public class Outer
                    {
                        protected internal sealed record SecretRequest : IRequest<Result<string>>;
                        protected internal sealed record SecretResponse;
                        public sealed record PublicRequest : IRequest<Result<SecretResponse>>;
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
                        using Headless.Mediator;
                        using Headless.Primitives;
                        using SharedContracts;

                        namespace Shop;

                        public sealed class Derived : Outer
                        {
                            public sealed class RequestHandler : IRequestHandler<SecretRequest, Result<string>>
                            {
                                ValueTask<Result<string>> IRequestHandler<SecretRequest, Result<string>>.HandleAsync(
                                    SecretRequest request,
                                    CancellationToken ct
                                ) => default;
                            }

                            public sealed class ResponseHandler : IRequestHandler<PublicRequest, Result<SecretResponse>>
                            {
                                ValueTask<Result<SecretResponse>> IRequestHandler<PublicRequest, Result<SecretResponse>>.HandleAsync(
                                    PublicRequest request,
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

        _Reported(driver)
            .Should()
            .Contain(message => message.StartsWith("HA005 RequestHandler:", StringComparison.Ordinal))
            .And.Contain(message => message.StartsWith("HA005 ResponseHandler:", StringComparison.Ordinal));
        GeneratorTestHelper.Errors(output.GetDiagnostics(AbortToken)).Should().BeEmpty();
    }

    [Fact]
    public void should_register_a_handler_with_dynamic_response_type()
    {
        var driver = _Run(
            """
            public sealed record AskDynamicList : IRequest<Result<System.Collections.Generic.List<dynamic>>>;
            public sealed class AskDynamicListHandler : IRequestHandler<AskDynamicList, Result<System.Collections.Generic.List<dynamic>>>
            {
                public ValueTask<Result<System.Collections.Generic.List<dynamic>>> HandleAsync(
                    AskDynamicList request,
                    CancellationToken ct
                ) => default;
            }

            public sealed record AskDynamicMap : IRequest<Result<System.Collections.Generic.Dictionary<string, dynamic[]>>>;
            public sealed class AskDynamicMapHandler
                : IRequestHandler<AskDynamicMap, Result<System.Collections.Generic.Dictionary<string, dynamic[]>>>
            {
                public ValueTask<Result<System.Collections.Generic.Dictionary<string, dynamic[]>>> HandleAsync(
                    AskDynamicMap request,
                    CancellationToken ct
                ) => default;
            }
            """,
            out var compilation
        );

        _Reported(driver).Should().BeEmpty();
        GeneratorTestHelper
            .Errors(compilation)
            .Should()
            .NotContain(diagnostic =>
                diagnostic.Location.SourceTree != null
                && diagnostic.Location.SourceTree.FilePath.EndsWith(".g.cs", StringComparison.Ordinal)
            );
        _Registered(driver)
            .Should()
            .Contain(
                "global::Shop.AskDynamicList, global::Headless.Primitives.Result<global::System.Collections.Generic.List<object>>, global::Shop.AskDynamicListHandler"
            )
            .And.Contain(
                "global::Shop.AskDynamicMap, global::Headless.Primitives.Result<global::System.Collections.Generic.Dictionary<string, object[]>>, global::Shop.AskDynamicMapHandler"
            );
    }

    private static GeneratorDriver _Run(string declaration, out ImmutableArray<Diagnostic> compilation) =>
        GeneratorTestHelper.Run(
            $"""
            using System.Threading;
            using System.Threading.Tasks;
            using Headless.Mediator;
            using Headless.Primitives;

            namespace Shop;

            {declaration
                .Replace("@Save", _HandleSave, StringComparison.Ordinal)
                .Replace("@Find", _HandleFind, StringComparison.Ordinal)}

            {_Common}
            """,
            out compilation
        );

    /// <summary>The type arguments of every registration, in the order the module makes them.</summary>
    private static IEnumerable<string> _Registered(GeneratorDriver driver) =>
        _Registration
            .Matches(GeneratorTestHelper.Source(driver, "AppModule.RequestHandlers.g.cs"))
            .Select(match => match.Groups["arguments"].Value);

    /// <summary>Every rule reported: its ID, the source text it points at, and its message.</summary>
    private static IEnumerable<string> _Reported(GeneratorDriver driver) =>
        driver
            .GetRunResult()
            .Diagnostics.Select(diagnostic =>
                $"{diagnostic.Id} {_TextAt(diagnostic.Location)}: {diagnostic.GetMessage(CultureInfo.InvariantCulture)}"
            );

    private static string _TextAt(Location location) => location.SourceTree!.GetText().ToString(location.SourceSpan);

    [GeneratedRegex(
        @"global::Headless\.Mediator\.SetupMediator\.AddRequestHandler<(?<arguments>.+)>\(services\);",
        RegexOptions.ExplicitCapture,
        matchTimeoutMilliseconds: 1000
    )]
    private static partial Regex _Registration { get; }
}
