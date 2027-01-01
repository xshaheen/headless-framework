// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text;
using Headless.Testing.Tests;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Emit;
using Microsoft.CodeAnalysis.Text;

namespace Tests.Messaging;

/// <summary>
/// HM014: a <c>RequestAsync&lt;TRequest, TResponse&gt;</c> call is checked against the responders the project can see,
/// in its own assembly or published by a referenced one, and absence of a responder is never reported.
/// </summary>
public sealed class RequestCallCheckTests : TestBase
{
    private const string _Usings = """
        using System.Threading;
        using System.Threading.Tasks;
        using Headless.Messaging;
        using Headless.Primitives;

        """;

    private const string _Contracts = """
        namespace Pricing
        {
            public sealed record GetQuote(string Sku);
            public sealed record Quote(decimal Price);
            public sealed record OtherQuote(decimal Price);

            public static class PricingTopics
            {
                public static readonly SignalTopic<GetQuote> GetQuote = new("pricing.get-quote");
            }
        }

        """;

    private const string _Responder = """
        namespace Pricing
        {
            [QueueConsumer("pricing.get-quote")]
            public sealed class GetQuoteResponder : IRespond<GetQuote, Quote>
            {
                public ValueTask<Result<Quote>> RespondAsync(ConsumeContext<GetQuote> context, CancellationToken cancellationToken) =>
                    new(new Quote(1m));
            }
        }

        """;

    [Fact]
    public void should_warn_when_the_call_expects_another_response_than_the_responder_answers_with()
    {
        // given
        var source = _Usings + _Contracts + _Responder + _Caller("Pricing.OtherQuote");

        // when
        var driver = GeneratorTestHelper.Run(source);

        // then
        var diagnostic = _Single(driver);
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Warning);
        diagnostic
            .GetMessage(CultureInfo.InvariantCulture)
            .Should()
            .Contain("'Pricing.OtherQuote' for 'Pricing.GetQuote'")
            .And.Contain("with 'Pricing.Quote'");
        _Text(diagnostic).Should().Be("RequestAsync<global::Pricing.GetQuote, global::Pricing.OtherQuote>");
    }

    [Fact]
    public void should_not_warn_when_the_call_expects_the_response_the_responder_answers_with()
    {
        // given
        var source = _Usings + _Contracts + _Responder + _Caller("Pricing.Quote");

        // when
        var driver = GeneratorTestHelper.Run(source);

        // then
        _HM014(driver).Should().BeEmpty();
    }

    [Fact]
    public void should_not_warn_when_no_responder_for_the_request_is_visible()
    {
        // given
        var source = _Usings + _Contracts + _Caller("Pricing.OtherQuote");

        // when
        var driver = GeneratorTestHelper.Run(source);

        // then
        _HM014(driver).Should().BeEmpty();
    }

    [Fact]
    public void should_warn_for_a_mismatched_referenced_responder_when_the_caller_declares_no_module()
    {
        // given: a thin caller project with no IModule declaration referencing a compiled responder assembly
        var responders = _Reference(_Generate(_Responder), ReferenceForm.Assembly);
        var source = _Usings + _Caller("Pricing.OtherQuote");

        // when
        var driver = GeneratorTestHelper.Run("ThinClient", source, [responders], out _, out _, declareModule: false);

        // then
        var diagnostic = _Single(driver);
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Warning);
        diagnostic
            .GetMessage(CultureInfo.InvariantCulture)
            .Should()
            .Contain("'Pricing.OtherQuote' for 'Pricing.GetQuote'")
            .And.Contain("with 'Pricing.Quote'");
    }

    [Fact]
    public void should_not_warn_against_an_unregistered_local_responder_when_the_project_declares_no_module()
    {
        // given: no IModule in this project, so the local responder is not registered by any generated module
        var source = _Usings + _Contracts + _Responder + _Caller("Pricing.OtherQuote");

        // when
        var driver = GeneratorTestHelper.Run("Moduleless", source, [], out _, out _, declareModule: false);

        // then
        _HM014(driver).Should().BeEmpty();
    }

    public static MatrixTheoryData<ReferenceForm, bool, bool> ReferencedResponders { get; } =
        new(Enum.GetValues<ReferenceForm>(), [true, false], [true, false]);

    /// <summary>
    /// A build hands the compiler the responder's assembly as a compiled file, a reference assembly without method bodies
    /// or private members when the project produces one, and an IDE hands it the other project's compilation.
    /// </summary>
    [Theory]
    [MemberData(nameof(ReferencedResponders))]
    public void should_check_the_call_against_a_responder_of_a_referenced_assembly(
        ReferenceForm form,
        bool isPublic,
        bool matches
    )
    {
        // given
        var responder = isPublic
            ? _Responder
            : _Responder.Replace("public sealed class", "internal sealed class", StringComparison.Ordinal);
        var responders = _Reference(_Generate(responder), form);
        var source = _Usings + _Caller(matches ? "Pricing.Quote" : "Pricing.OtherQuote");

        // when
        var driver = GeneratorTestHelper.Run("Checkout", source, [responders], out var diagnostics, out _);

        // then
        Tests.GeneratorTestHelper.Errors(diagnostics).Should().BeEmpty();

        if (matches)
        {
            _HM014(driver).Should().BeEmpty();
        }
        else
        {
            _Single(driver).GetMessage(CultureInfo.InvariantCulture).Should().Contain("with 'Pricing.Quote'");
        }
    }

    [Fact]
    public void should_check_the_call_when_the_responder_takes_its_interface_from_a_base_the_caller_does_not_reference()
    {
        // given
        const string bases =
            _Usings
            + """
                namespace Bases
                {
                    public abstract class Responder<TRequest, TResponse> : IRespond<TRequest, TResponse>
                        where TRequest : class
                        where TResponse : class
                    {
                        public abstract ValueTask<Result<TResponse>> RespondAsync(ConsumeContext<TRequest> context, CancellationToken cancellationToken);
                    }
                }
                """;
        const string responder = """
            namespace Pricing
            {
                [QueueConsumer("pricing.get-quote")]
                public sealed class GetQuoteResponder : Bases.Responder<GetQuote, Quote>
                {
                    public override ValueTask<Result<Quote>> RespondAsync(ConsumeContext<GetQuote> context, CancellationToken cancellationToken) =>
                        new(new Quote(1m));
                }
            }
            """;
        var basesReference = _Reference(
            GeneratorTestHelper.CreateCompilation("Bases", [("Bases.cs", bases)], module: ""),
            ReferenceForm.Assembly
        );
        var responders = _Reference(_Generate(responder, basesReference), ReferenceForm.Assembly);
        var source = _Usings + _Caller("Pricing.OtherQuote");

        // when
        var driver = GeneratorTestHelper.Run("Checkout", source, [responders], out var diagnostics, out _);

        // then
        Tests.GeneratorTestHelper.Errors(diagnostics).Should().BeEmpty();
        _Single(driver).GetMessage(CultureInfo.InvariantCulture).Should().Contain("with 'Pricing.Quote'");
    }

    [Fact]
    public void should_not_read_facts_of_a_format_it_does_not_know()
    {
        // given - an assembly built by a later framework, whose facts may mean something else
        var responders = _Generate(_Responder);
        var facts = responders.SyntaxTrees.Single(tree =>
            tree.FilePath.EndsWith("AppModule.Facts.g.cs", StringComparison.Ordinal)
        );
        var later = facts
            .GetText(AbortToken)
            .ToString()
            .Replace("ModuleManifest(1,", "ModuleManifest(99,", StringComparison.Ordinal);
        later.Should().Contain("ModuleManifest(99,");
        var reference = responders
            .ReplaceSyntaxTree(facts, facts.WithChangedText(SourceText.From(later, Encoding.UTF8)))
            .ToMetadataReference();
        var source = _Usings + _Caller("Pricing.OtherQuote");

        // when
        var driver = GeneratorTestHelper.Run("Checkout", source, [reference], out _, out _);

        // then
        _HM014(driver).Should().BeEmpty();
    }

    [Fact]
    public void should_not_see_a_responder_of_a_project_that_opted_out_of_its_module()
    {
        // given
        var responders = GeneratorTestHelper.CreateCompilation(
            "Pricing.Responders",
            [("Pricing.cs", _Usings + _Contracts + _Responder)]
        );
        var source = _Usings + _Caller("Pricing.OtherQuote");

        // when
        var driver = GeneratorTestHelper.Run(
            "Checkout",
            source,
            [responders.ToMetadataReference()],
            out var diagnostics,
            out _
        );

        // then
        Tests.GeneratorTestHelper.Errors(diagnostics).Should().BeEmpty();
        _HM014(driver).Should().BeEmpty();
    }

    [Fact]
    public void should_check_a_conditional_call()
    {
        // given
        const string source =
            _Usings
            + _Contracts
            + _Responder
            + """
                namespace Checkout
                {
                    public sealed class Pricing(IRequestClient? requests)
                    {
                        public Task<global::Headless.Primitives.Result<global::Pricing.OtherQuote>>? QuoteAsync() =>
                            requests?.RequestAsync<global::Pricing.GetQuote, global::Pricing.OtherQuote>(global::Pricing.PricingTopics.GetQuote, new global::Pricing.GetQuote("sku"));
                    }
                }
                """;

        // when
        var driver = GeneratorTestHelper.Run(source);

        // then
        _Single(driver);
    }

    [Fact]
    public void should_skip_a_call_whose_type_arguments_are_type_parameters()
    {
        // given
        const string source =
            _Usings
            + _Contracts
            + _Responder
            + """
                namespace Checkout
                {
                    public sealed class Requests(IRequestClient requests)
                    {
                        public Task<global::Headless.Primitives.Result<TResponse>> SendAsync<TRequest, TResponse>(SignalTopic<TRequest> topic, TRequest request)
                            where TRequest : class
                            where TResponse : class => requests.RequestAsync<TRequest, TResponse>(topic, request);
                    }
                }
                """;

        // when
        var driver = GeneratorTestHelper.Run(source);

        // then
        _HM014(driver).Should().BeEmpty();
    }

    [Fact]
    public void should_ignore_a_request_async_method_on_another_type()
    {
        // given
        const string source =
            _Usings
            + _Contracts
            + _Responder
            + """
                namespace Checkout
                {
                    public sealed class OtherClient
                    {
                        public Task<TResponse> RequestAsync<TRequest, TResponse>(TRequest request) => Task.FromResult(default(TResponse)!);
                    }

                    public static class Caller
                    {
                        public static Task<global::Pricing.OtherQuote> QuoteAsync(OtherClient client) =>
                            client.RequestAsync<global::Pricing.GetQuote, global::Pricing.OtherQuote>(new global::Pricing.GetQuote("sku"));
                    }
                }
                """;

        // when
        var driver = GeneratorTestHelper.Run(source);

        // then
        _HM014(driver).Should().BeEmpty();
    }

    [Fact]
    public void should_state_each_responder_as_a_module_fact()
    {
        // given
        const string source = _Usings + _Contracts + _Responder;

        // when
        var driver = GeneratorTestHelper.Run(source, out var diagnostics);

        // then
        diagnostics.Should().NotContain(diagnostic => diagnostic.Severity >= DiagnosticSeverity.Warning);
        Tests
            .GeneratorTestHelper.Source(driver, "AppModule.Facts.g.cs")
            .Should()
            .Contain(
                """ModuleFact("responder", typeof(global::Pricing.GetQuoteResponder), Identity = "pricing.get-quote", Related = typeof(global::Headless.Messaging.IRespond<global::Pricing.GetQuote, global::Pricing.Quote>))"""
            );
    }

    [Fact]
    public void should_warn_when_a_get_reply_call_expects_another_response_than_the_responder_answers_with()
    {
        // given — the call reads the reply with its headers instead of the bare response
        var source = _Usings + _Contracts + _Responder + _ReplyCaller("Pricing.OtherQuote");

        // when
        var driver = GeneratorTestHelper.Run(source);

        // then
        _Single(driver)
            .GetMessage(CultureInfo.InvariantCulture)
            .Should()
            .Contain("'Pricing.OtherQuote' for 'Pricing.GetQuote'");
    }

    private static string _ReplyCaller(string responseType) => $$"""
        namespace Checkout
        {
            public sealed class CheckoutPricing(IRequestClient requests)
            {
                public Task<global::Headless.Primitives.Result<Reply<global::{{responseType}}>>> QuoteAsync(CancellationToken cancellationToken) =>
                    requests.GetReplyAsync<global::Pricing.GetQuote, global::{{responseType}}>(global::Pricing.PricingTopics.GetQuote, new global::Pricing.GetQuote("sku"), cancellationToken: cancellationToken);
            }
        }
        """;

    /// <summary>
    /// A caller that requests a <c>Pricing.GetQuote</c> and expects <paramref name="responseType"/>; it names the contract
    /// types fully, so it compiles both beside the contracts and in an assembly that references them.
    /// </summary>
    private static string _Caller(string responseType) => $$"""
        namespace Checkout
        {
            public sealed class CheckoutPricing(IRequestClient requests)
            {
                public Task<global::Headless.Primitives.Result<global::{{responseType}}>> QuoteAsync(CancellationToken cancellationToken) =>
                    requests.RequestAsync<global::Pricing.GetQuote, global::{{responseType}}>(global::Pricing.PricingTopics.GetQuote, new global::Pricing.GetQuote("sku"), cancellationToken: cancellationToken);
            }
        }
        """;

    /// <summary>Compiles the contracts and the responder, with the generator.</summary>
    private static Compilation _Generate(string responder, params MetadataReference[] references)
    {
        GeneratorTestHelper.Run(
            "Pricing.Responders",
            _Usings + _Contracts + responder,
            references,
            out var diagnostics,
            out var output
        );
        diagnostics.Should().NotContain(diagnostic => diagnostic.Severity >= DiagnosticSeverity.Warning);

        return output;
    }

    private static MetadataReference _Reference(Compilation compilation, ReferenceForm form)
    {
        if (form == ReferenceForm.Project)
        {
            return compilation.ToMetadataReference();
        }

        using var image = new MemoryStream();
        var options = new EmitOptions(
            metadataOnly: form == ReferenceForm.ReferenceAssembly,
            includePrivateMembers: form != ReferenceForm.ReferenceAssembly
        );
        compilation.Emit(image, options: options).Success.Should().BeTrue();

        return MetadataReference.CreateFromImage(image.ToArray());
    }

    public enum ReferenceForm
    {
        Project,
        Assembly,
        ReferenceAssembly,
    }

    private static IEnumerable<Diagnostic> _HM014(GeneratorDriver driver) =>
        GeneratorTestHelper
            .GeneratorDiagnostics(driver)
            .Where(diagnostic => string.Equals(diagnostic.Id, "HM014", StringComparison.Ordinal));

    private static Diagnostic _Single(GeneratorDriver driver) => _HM014(driver).Should().ContainSingle().Which;

    private static string _Text(Diagnostic diagnostic) =>
        diagnostic.Location.SourceTree!.GetText().ToString(diagnostic.Location.SourceSpan);
}
