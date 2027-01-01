// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Reflection;
using Headless.Modules.Generator.Messaging;
using Headless.Testing.Tests;
using Microsoft.CodeAnalysis;

namespace Tests.Messaging;

/// <summary>
/// The declaration rules of the messaging section: what one consumer class registers, and every rule that fails or
/// warns at build time instead of at startup.
/// </summary>
public sealed class MessagingSectionTests : TestBase
{
    private const string _Usings = """
        using System.Threading;
        using System.Threading.Tasks;
        using Headless.Messaging;
        using Headless.Primitives;

        """;

    private const string _PolicyUsing = """
        using Headless.Reliability;

        """;

    [Fact]
    public void should_register_one_consumer_entry_per_implemented_message_with_one_dispatcher()
    {
        // given
        const string source =
            _Usings
            + """
                namespace Billing;

                public sealed record InvoiceIssued(string Number);
                public sealed record InvoicePaid(string Number);

                [BusConsumer("billing.invoice-projection")]
                public sealed class InvoiceProjection : IConsume<InvoiceIssued>, IConsume<InvoicePaid>
                {
                    public ValueTask<Result> ConsumeAsync(ConsumeContext<InvoiceIssued> context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
                    public ValueTask<Result> ConsumeAsync(ConsumeContext<InvoicePaid> context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
                }
                """;

        // when
        var generated = _GenerateClean(source);

        // then
        _RegistrationLines(generated)
            .Should()
            .Equal(
                "catalog.AddBusConsumer<global::Billing.InvoiceProjection, global::Billing.InvoiceIssued>(\"billing.invoice-projection\", everyInstance: false, dispatch: Dispatch_Billing_InvoiceProjection);",
                "catalog.AddBusConsumer<global::Billing.InvoiceProjection, global::Billing.InvoicePaid>(\"billing.invoice-projection\", everyInstance: false, dispatch: Dispatch_Billing_InvoiceProjection);"
            );
        generated
            .Should()
            .Contain("case global::Headless.Messaging.ConsumeContext<global::Billing.InvoiceIssued> typed:")
            .And.Contain("case global::Headless.Messaging.ConsumeContext<global::Billing.InvoicePaid> typed:");
    }

    [Fact]
    public void should_record_the_every_instance_flag()
    {
        // given
        const string source =
            _Usings
            + """
                namespace Billing;

                public sealed record PriceChanged(string Sku);

                [BusConsumer("billing.price-cache", EveryInstance = true)]
                public sealed class PriceCache : IConsume<PriceChanged>, IOnSubscriptionEstablished
                {
                    public ValueTask<Result> ConsumeAsync(ConsumeContext<PriceChanged> context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
                    public ValueTask OnSubscriptionEstablishedAsync(SubscriptionEstablishedContext context, CancellationToken cancellationToken) => default;
                }
                """;

        // when
        var generated = _GenerateClean(source);

        // then
        _RegistrationLines(generated)
            .Should()
            .ContainSingle()
            .Which.Should()
            .Contain(
                "(\"billing.price-cache\", everyInstance: true, dispatch: Dispatch_Billing_PriceCache, "
                    + "onSubscriptionEstablished: OnSubscriptionEstablished_Billing_PriceCache);"
            );
    }

    [Fact]
    public void should_register_a_queue_consumer_without_an_every_instance_argument()
    {
        // given
        const string source =
            _Usings
            + """
                namespace Billing;

                public sealed record IssueInvoiceCommand(string OrderId);

                [QueueConsumer("billing.issue-invoice")]
                public sealed class IssueInvoice : IConsume<IssueInvoiceCommand>
                {
                    public ValueTask<Result> ConsumeAsync(ConsumeContext<IssueInvoiceCommand> context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
                }
                """;

        // when
        var generated = _GenerateClean(source);

        // then
        _RegistrationLines(generated)
            .Should()
            .Equal(
                "catalog.AddQueueConsumer<global::Billing.IssueInvoice, global::Billing.IssueInvoiceCommand>(\"billing.issue-invoice\");"
            );
    }

    [Fact]
    public void should_fail_at_the_attribute_when_the_class_implements_no_consume_interface()
    {
        // given
        const string source =
            _Usings
            + """
                namespace Billing;

                [QueueConsumer("billing.nothing")]
                public sealed class NotAConsumer;
                """;

        // when
        var driver = GeneratorTestHelper.Run(source);

        // then
        var diagnostic = _Single(driver, "HM003");
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Error);
        _Text(diagnostic).Should().Be("QueueConsumer(\"billing.nothing\")");
        _ShouldRegisterNothing(driver);
    }

    [Fact]
    public void should_fail_the_second_queue_consumer_for_one_message()
    {
        // given
        const string source =
            _Usings
            + """
                namespace Billing;

                public sealed record IssueInvoiceCommand(string OrderId);

                [QueueConsumer("billing.issue-invoice")]
                public sealed class IssueInvoice : IConsume<IssueInvoiceCommand>
                {
                    public ValueTask<Result> ConsumeAsync(ConsumeContext<IssueInvoiceCommand> context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
                }

                [QueueConsumer("billing.issue-invoice-again")]
                public sealed class IssueInvoiceAgain : IConsume<IssueInvoiceCommand>
                {
                    public ValueTask<Result> ConsumeAsync(ConsumeContext<IssueInvoiceCommand> context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
                }
                """;

        // when
        var driver = GeneratorTestHelper.Run(source);

        // then
        var diagnostic = _Single(driver, "HM004");
        diagnostic.GetMessage(CultureInfo.InvariantCulture).Should().Contain("Billing.IssueInvoiceCommand");
        _Text(diagnostic).Should().Be("QueueConsumer(\"billing.issue-invoice-again\")");
        _ShouldRegisterNothing(driver);
    }

    [Fact]
    public void should_allow_bus_consumers_for_a_message_that_has_a_queue_consumer()
    {
        // given
        const string source =
            _Usings
            + """
                namespace Billing;

                public sealed record InvoiceIssued(string Number);

                [QueueConsumer("billing.issue-invoice")]
                public sealed class QueueSide : IConsume<InvoiceIssued>
                {
                    public ValueTask<Result> ConsumeAsync(ConsumeContext<InvoiceIssued> context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
                }

                [BusConsumer("billing.projection")]
                public sealed class BusSide : IConsume<InvoiceIssued>
                {
                    public ValueTask<Result> ConsumeAsync(ConsumeContext<InvoiceIssued> context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
                }

                [BusConsumer("audit.projection")]
                public sealed class OtherBusSide : IConsume<InvoiceIssued>
                {
                    public ValueTask<Result> ConsumeAsync(ConsumeContext<InvoiceIssued> context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
                }
                """;

        // when
        var generated = _GenerateClean(source);

        // then
        _RegistrationLines(generated).Should().HaveCount(3);
    }

    [Theory]
    [InlineData("Identities.Value()", true)]
    [InlineData("Identities.Field", true)]
    [InlineData("\"billing\"", false)]
    [InlineData("\"billing.\"", false)]
    [InlineData("\" billing.projection\"", false)]
    [InlineData("null", false)]
    public void should_fail_an_identity_that_is_not_a_constant_in_owner_name_form(
        string identityExpression,
        bool isCompilerError
    )
    {
        // given
        var source =
            _Usings
            + $$"""
                namespace Billing;

                public static class Identities
                {
                    public static readonly string Field = "billing.projection";
                    public static string Value() => "billing.projection";
                }

                public sealed record InvoiceIssued(string Number);

                [BusConsumer({{identityExpression}})]
                public sealed class Projection : IConsume<InvoiceIssued>
                {
                    public ValueTask<Result> ConsumeAsync(ConsumeContext<InvoiceIssued> context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
                }
                """;

        // when
        var driver = GeneratorTestHelper.Run(source, out var diagnostics);

        // then
        _Single(driver, "HM001").Severity.Should().Be(DiagnosticSeverity.Error);
        _ShouldRegisterNothing(driver);
        if (isCompilerError)
        {
            // CS0182: an attribute argument must be a constant expression.
            diagnostics.Should().Contain(diagnostic => diagnostic.Id == "CS0182");
        }
    }

    [Fact]
    public void should_fail_a_duplicate_identity_within_a_lane_and_allow_it_across_lanes()
    {
        // given
        const string duplicate =
            _Usings
            + """
                namespace Billing;

                public sealed record A(int Id);
                public sealed record B(int Id);

                [BusConsumer("billing.projection")]
                public sealed class First : IConsume<A>
                {
                    public ValueTask<Result> ConsumeAsync(ConsumeContext<A> context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
                }

                [BusConsumer("billing.projection")]
                public sealed class Second : IConsume<B>
                {
                    public ValueTask<Result> ConsumeAsync(ConsumeContext<B> context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
                }
                """;
        var acrossLanes = duplicate.Replace(
            "[BusConsumer(\"billing.projection\")]\npublic sealed class Second",
            "[QueueConsumer(\"billing.projection\")]\npublic sealed class Second",
            StringComparison.Ordinal
        );

        // when
        var duplicateDriver = GeneratorTestHelper.Run(duplicate);
        var acrossLanesDriver = GeneratorTestHelper.Run(acrossLanes, out var acrossLanesDiagnostics);

        // then
        var diagnostic = _Single(duplicateDriver, "HM002");
        diagnostic.GetMessage(CultureInfo.InvariantCulture).Should().Contain("Bus").And.Contain("billing.projection");
        diagnostic
            .Location.SourceSpan.Start.Should()
            .Be(duplicate.LastIndexOf("BusConsumer(\"billing.projection\")", StringComparison.Ordinal));
        _ShouldRegisterNothing(duplicateDriver);
        acrossLanes.Should().NotBe(duplicate);
        acrossLanesDiagnostics.Should().NotContain(x => x.Severity == DiagnosticSeverity.Error);
        _RegistrationLines(GeneratorTestHelper.Source(acrossLanesDriver)).Should().HaveCount(2);
    }

    [Theory]
    [InlineData("BusConsumer(\"billing.cache\")")]
    [InlineData("QueueConsumer(\"billing.cache\")")]
    public void should_warn_when_a_competing_consumer_implements_the_subscription_hook(string attribute)
    {
        // given
        var source =
            _Usings
            + $$"""
                namespace Billing;

                public sealed record PriceChanged(string Sku);

                [{{attribute}}]
                public sealed class PriceCache : IConsume<PriceChanged>, IOnSubscriptionEstablished
                {
                    public ValueTask<Result> ConsumeAsync(ConsumeContext<PriceChanged> context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
                    public ValueTask OnSubscriptionEstablishedAsync(SubscriptionEstablishedContext context, CancellationToken cancellationToken) => default;
                }
                """;

        // when
        var driver = GeneratorTestHelper.Run(source, out var diagnostics);

        // then
        _Single(driver, "HM006").Severity.Should().Be(DiagnosticSeverity.Warning);
        diagnostics.Should().NotContain(x => x.Severity == DiagnosticSeverity.Error);
        _RegistrationLines(GeneratorTestHelper.Source(driver))
            .Should()
            .ContainSingle("a warning does not stop registration");
    }

    [Fact]
    public void should_fail_a_consumer_class_or_message_type_the_generated_code_cannot_name()
    {
        // given
        const string source =
            _Usings
            + """
                namespace Billing;

                public sealed record Visible(int Id);

                public sealed class Outer
                {
                    [BusConsumer("billing.hidden")]
                    private sealed class Hidden : IConsume<Visible>
                    {
                        public ValueTask<Result> ConsumeAsync(ConsumeContext<Visible> context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
                    }
                }

                [BusConsumer("billing.private-message")]
                public sealed class PrivateMessage : IConsume<PrivateMessage.Secret>
                {
                    private sealed record Secret(int Id);

                    ValueTask<Result> IConsume<Secret>.ConsumeAsync(ConsumeContext<Secret> context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
                }
                """;

        // when
        var driver = GeneratorTestHelper.Run(source);

        // then
        GeneratorTestHelper
            .GeneratorDiagnostics(driver)
            .Where(x => string.Equals(x.Id, "HM007", StringComparison.Ordinal))
            .Select(x => x.GetMessage(CultureInfo.InvariantCulture))
            .Should()
            .SatisfyRespectively(
                first => first.Should().Contain("Billing.Outer.Hidden"),
                second => second.Should().Contain("Billing.PrivateMessage.Secret")
            );
        _ShouldRegisterNothing(driver);
    }

    [Fact]
    public void should_register_an_accessible_nested_consumer_by_its_qualified_name()
    {
        // given
        const string source =
            _Usings
            + """
                namespace Billing;

                public sealed record Visible(int Id);

                public static class Handlers
                {
                    [BusConsumer("billing.nested")]
                    internal sealed class Nested : IConsume<Visible>
                    {
                        public ValueTask<Result> ConsumeAsync(ConsumeContext<Visible> context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
                    }
                }
                """;

        // when
        var generated = _GenerateClean(source);

        // then
        _RegistrationLines(generated)
            .Should()
            .Equal(
                "catalog.AddBusConsumer<global::Billing.Handlers.Nested, global::Billing.Visible>(\"billing.nested\", everyInstance: false);"
            );
    }

    [Theory]
    [InlineData("public abstract class Projection")]
    [InlineData("public sealed class Projection<T>")]
    public void should_fail_an_abstract_or_generic_consumer_class(string declaration)
    {
        // given
        var source =
            _Usings
            + $$"""
                namespace Billing;

                public sealed record Visible(int Id);

                [BusConsumer("billing.projection")]
                {{declaration}} : IConsume<Visible>
                {
                    public ValueTask<Result> ConsumeAsync(ConsumeContext<Visible> context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
                }
                """;

        // when
        var driver = GeneratorTestHelper.Run(source);

        // then
        _Single(driver, "HM008").Severity.Should().Be(DiagnosticSeverity.Error);
        _ShouldRegisterNothing(driver);
    }

    [Fact]
    public void should_fail_a_class_that_declares_both_lanes()
    {
        // given
        const string source =
            _Usings
            + """
                namespace Billing;

                public sealed record Visible(int Id);

                [BusConsumer("billing.projection")]
                [QueueConsumer("billing.command")]
                public sealed class BothLanes : IConsume<Visible>
                {
                    public ValueTask<Result> ConsumeAsync(ConsumeContext<Visible> context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
                }
                """;

        // when
        var driver = GeneratorTestHelper.Run(source);

        // then
        _Single(driver, "HM009").GetMessage(CultureInfo.InvariantCulture).Should().Contain("Billing.BothLanes");
        _ShouldRegisterNothing(driver);
    }

    [Theory]
    [InlineData("QueueConsumer(\"billing.charge\", FailurePolicy = typeof(PaymentsPolicy))", "AddQueueConsumer")]
    [InlineData("BusConsumer(\"billing.charge\", FailurePolicy = typeof(PaymentsPolicy))", "AddBusConsumer")]
    public void should_register_a_declared_failure_policy_as_a_factory(string attribute, string method)
    {
        // given
        var source =
            _Usings
            + _PolicyUsing
            + $$"""
                namespace Billing;

                public sealed record ChargeCard(string OrderId);

                public sealed class PaymentsPolicy : FailurePolicy
                {
                    protected override void Configure(FailurePolicyBuilder policy) => policy.Immediate(retries: 2);
                }

                [{{attribute}}]
                public sealed class Charge : IConsume<ChargeCard>
                {
                    public ValueTask<Result> ConsumeAsync(ConsumeContext<ChargeCard> context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
                }
                """;

        // when
        var generated = _GenerateClean(source);

        // then
        _RegistrationLines(generated)
            .Should()
            .ContainSingle()
            .Which.Should()
            .StartWith($"catalog.{method}<global::Billing.Charge, global::Billing.ChargeCard>(")
            .And.EndWith(", failurePolicy: static () => new global::Billing.PaymentsPolicy());");
    }

    [Theory]
    [InlineData("public sealed class Policy { }", "typeof(Policy)")]
    [InlineData("public sealed class Policy { }", "typeof(Policy[])")]
    [InlineData(
        "public abstract class Policy : FailurePolicy { protected override void Configure(FailurePolicyBuilder policy) { } }",
        "typeof(Policy)"
    )]
    [InlineData(
        "public sealed class Policy<T> : FailurePolicy { protected override void Configure(FailurePolicyBuilder policy) { } }",
        "typeof(Policy<>)"
    )]
    [InlineData(
        "public sealed class Policy : FailurePolicy { private Policy() { } protected override void Configure(FailurePolicyBuilder policy) { } }",
        "typeof(Policy)"
    )]
    [InlineData(
        "public sealed class Policy : FailurePolicy { public Policy(int retries) { } protected override void Configure(FailurePolicyBuilder policy) { } }",
        "typeof(Policy)"
    )]
    [InlineData(
        "file sealed class Policy : FailurePolicy { protected override void Configure(FailurePolicyBuilder policy) { } }",
        "typeof(Policy)"
    )]
    public void should_fail_a_failure_policy_type_the_generated_factory_cannot_construct(
        string declaration,
        string policy
    )
    {
        // given
        var source =
            _Usings
            + _PolicyUsing
            + $$"""
                namespace Billing;

                public sealed record ChargeCard(string OrderId);

                {{declaration}}

                [QueueConsumer("billing.charge", FailurePolicy = {{policy}})]
                public sealed class Charge : IConsume<ChargeCard>
                {
                    public ValueTask<Result> ConsumeAsync(ConsumeContext<ChargeCard> context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
                }
                """;

        // when
        var driver = GeneratorTestHelper.Run(source);

        // then
        var diagnostic = _Single(driver, "HM005");
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Error);
        diagnostic.GetMessage(CultureInfo.InvariantCulture).Should().Contain("Billing.").And.Contain("Charge");
        _ShouldRegisterNothing(driver);
    }

    [Fact]
    public void should_fail_a_failure_policy_on_an_every_instance_consumer()
    {
        // given
        const string source =
            _Usings
            + _PolicyUsing
            + """
                namespace Billing;

                public sealed record PriceChanged(string Sku);

                public sealed class CachePolicy : FailurePolicy
                {
                    protected override void Configure(FailurePolicyBuilder policy) => policy.Immediate(retries: 2);
                }

                [BusConsumer("billing.price-cache", EveryInstance = true, FailurePolicy = typeof(CachePolicy))]
                public sealed class PriceCache : IConsume<PriceChanged>
                {
                    public ValueTask<Result> ConsumeAsync(ConsumeContext<PriceChanged> context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
                }
                """;

        // when
        var driver = GeneratorTestHelper.Run(source);

        // then
        var diagnostic = _Single(driver, "HM010");
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Error);
        diagnostic.GetMessage(CultureInfo.InvariantCulture).Should().Contain("PriceCache");
        GeneratorTestHelper.GeneratorDiagnostics(driver).Should().NotContain(x => x.Id == "HM005");
        _ShouldRegisterNothing(driver);
    }

    [Fact]
    public void should_register_a_queue_responder_with_its_response_type_without_a_consume_interface()
    {
        // given
        const string source =
            _Usings
            + """
                namespace Pricing;

                public sealed record GetQuote(string Sku);
                public sealed record Quote(decimal Price);

                [QueueConsumer("pricing.get-quote")]
                public sealed class GetQuoteResponder : IRespond<GetQuote, Quote>
                {
                    public ValueTask<Result<Quote>> RespondAsync(ConsumeContext<GetQuote> context, CancellationToken cancellationToken) =>
                        new(new Quote(1m));
                }
                """;

        // when
        var generated = _GenerateClean(source);

        // then
        _RegistrationLines(generated)
            .Should()
            .Equal(
                "catalog.AddQueueResponder<global::Pricing.GetQuoteResponder, global::Pricing.GetQuote, global::Pricing.Quote>(\"pricing.get-quote\", dispatch: Dispatch_Pricing_GetQuoteResponder);"
            );
    }

    [Fact]
    public void should_register_the_consumed_and_the_responded_messages_of_one_queue_class()
    {
        // given
        const string source =
            _Usings
            + """
                namespace Pricing;

                public sealed record GetQuote(string Sku);
                public sealed record Quote(decimal Price);
                public sealed record RefreshPrices(int Version);

                [QueueConsumer("pricing.desk")]
                public sealed class PricingDesk : IRespond<GetQuote, Quote>, IConsume<RefreshPrices>
                {
                    public ValueTask<Result<Quote>> RespondAsync(ConsumeContext<GetQuote> context, CancellationToken cancellationToken) =>
                        new(new Quote(1m));
                    public ValueTask<Result> ConsumeAsync(ConsumeContext<RefreshPrices> context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
                }
                """;

        // when
        var generated = _GenerateClean(source);

        // then
        _RegistrationLines(generated)
            .Should()
            .Equal(
                "catalog.AddQueueConsumer<global::Pricing.PricingDesk, global::Pricing.RefreshPrices>(\"pricing.desk\", dispatch: Dispatch_Pricing_PricingDesk);",
                "catalog.AddQueueResponder<global::Pricing.PricingDesk, global::Pricing.GetQuote, global::Pricing.Quote>(\"pricing.desk\", dispatch: Dispatch_Pricing_PricingDesk);"
            );
    }

    [Fact]
    public void should_fail_a_responder_on_the_bus_lane()
    {
        // given
        const string source =
            _Usings
            + """
                namespace Pricing;

                public sealed record GetQuote(string Sku);
                public sealed record Quote(decimal Price);

                [BusConsumer("pricing.get-quote")]
                public sealed class GetQuoteResponder : IRespond<GetQuote, Quote>
                {
                    public ValueTask<Result<Quote>> RespondAsync(ConsumeContext<GetQuote> context, CancellationToken cancellationToken) =>
                        new(new Quote(1m));
                }
                """;

        // when
        var driver = GeneratorTestHelper.Run(source);

        // then
        var diagnostic = _Single(driver, "HM011");
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Error);
        diagnostic.GetMessage(CultureInfo.InvariantCulture).Should().Contain("GetQuoteResponder");
        _Text(diagnostic).Should().Be("BusConsumer(\"pricing.get-quote\")");
        GeneratorTestHelper.GeneratorDiagnostics(driver).Should().NotContain(x => x.Id == "HM003");
        _ShouldRegisterNothing(driver);
    }

    [Fact]
    public void should_fail_a_class_that_consumes_and_responds_to_the_same_message()
    {
        // given
        const string source =
            _Usings
            + """
                namespace Pricing;

                public sealed record GetQuote(string Sku);
                public sealed record Quote(decimal Price);

                [QueueConsumer("pricing.get-quote")]
                public sealed class GetQuoteResponder : IConsume<GetQuote>, IRespond<GetQuote, Quote>
                {
                    public ValueTask<Result> ConsumeAsync(ConsumeContext<GetQuote> context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
                    public ValueTask<Result<Quote>> RespondAsync(ConsumeContext<GetQuote> context, CancellationToken cancellationToken) =>
                        new(new Quote(1m));
                }
                """;

        // when
        var driver = GeneratorTestHelper.Run(source);

        // then
        var diagnostic = _Single(driver, "HM012");
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Error);
        diagnostic
            .GetMessage(CultureInfo.InvariantCulture)
            .Should()
            .Contain("GetQuoteResponder")
            .And.Contain("Pricing.GetQuote");
        _Text(diagnostic).Should().Be("QueueConsumer(\"pricing.get-quote\")");
        GeneratorTestHelper.GeneratorDiagnostics(driver).Should().NotContain(x => x.Id == "HM004");
        _ShouldRegisterNothing(driver);
    }

    [Fact]
    public void should_fail_a_class_that_responds_to_one_request_with_two_response_types()
    {
        // given
        const string source =
            _Usings
            + """
                namespace Pricing;

                public sealed record GetQuote(string Sku);
                public sealed record Quote(decimal Price);
                public sealed record OtherQuote(decimal Price);

                [QueueConsumer("pricing.get-quote")]
                public sealed class GetQuoteResponder : IRespond<GetQuote, Quote>, IRespond<GetQuote, OtherQuote>
                {
                    public ValueTask<Result<Quote>> RespondAsync(ConsumeContext<GetQuote> context, CancellationToken cancellationToken) =>
                        new(new Quote(1m));
                    ValueTask<Result<OtherQuote>> IRespond<GetQuote, OtherQuote>.RespondAsync(ConsumeContext<GetQuote> context, CancellationToken cancellationToken) =>
                        new(new OtherQuote(1m));
                }
                """;

        // when
        var driver = GeneratorTestHelper.Run(source);

        // then
        var diagnostic = _Single(driver, "HM013");
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Error);
        diagnostic
            .GetMessage(CultureInfo.InvariantCulture)
            .Should()
            .Contain("GetQuoteResponder")
            .And.Contain("Pricing.GetQuote")
            .And.Contain("Pricing.Quote")
            .And.Contain("Pricing.OtherQuote");
        _Text(diagnostic).Should().Be("QueueConsumer(\"pricing.get-quote\")");
        _ShouldRegisterNothing(driver);
    }

    [Fact]
    public void should_fail_a_plain_queue_consumer_for_a_message_that_has_a_responder()
    {
        // given
        const string source =
            _Usings
            + """
                namespace Pricing;

                public sealed record GetQuote(string Sku);
                public sealed record Quote(decimal Price);

                [QueueConsumer("pricing.get-quote")]
                public sealed class GetQuoteResponder : IRespond<GetQuote, Quote>
                {
                    public ValueTask<Result<Quote>> RespondAsync(ConsumeContext<GetQuote> context, CancellationToken cancellationToken) =>
                        new(new Quote(1m));
                }

                [QueueConsumer("pricing.get-quote-audit")]
                public sealed class GetQuoteAudit : IConsume<GetQuote>
                {
                    public ValueTask<Result> ConsumeAsync(ConsumeContext<GetQuote> context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
                }
                """;

        // when
        var driver = GeneratorTestHelper.Run(source);

        // then
        var diagnostic = _Single(driver, "HM004");
        diagnostic.GetMessage(CultureInfo.InvariantCulture).Should().Contain("Pricing.GetQuote");
        _Text(diagnostic).Should().Be("QueueConsumer(\"pricing.get-quote-audit\")");
        _ShouldRegisterNothing(driver);
    }

    [Fact]
    public void should_fail_a_response_type_the_generated_code_cannot_name()
    {
        // given
        const string source =
            _Usings
            + """
                namespace Pricing;

                public sealed record GetQuote(string Sku);

                [QueueConsumer("pricing.get-quote")]
                public sealed class GetQuoteResponder : IRespond<GetQuote, GetQuoteResponder.Secret>
                {
                    private sealed record Secret(decimal Price);

                    ValueTask<Result<Secret>> IRespond<GetQuote, Secret>.RespondAsync(ConsumeContext<GetQuote> context, CancellationToken cancellationToken) =>
                        new(new Secret(1m));
                }
                """;

        // when
        var driver = GeneratorTestHelper.Run(source);

        // then
        _Single(driver, "HM007").GetMessage(CultureInfo.InvariantCulture).Should().Contain("GetQuoteResponder.Secret");
        _ShouldRegisterNothing(driver);
    }

    [Fact]
    public void should_fail_a_cross_assembly_protected_internal_message_type_that_generated_code_cannot_access()
    {
        // given — a base class in another assembly implements IConsume<ProtectedInternalEvent>; a derived consumer
        // compiles cleanly without InternalsVisibleTo, but top-level generated code cannot reference the message type
        const string baseSource =
            _Usings
            + """
                namespace SharedContracts;

                public abstract class BaseEventHost : IConsume<BaseEventHost.SecretEvent>
                {
                    protected internal sealed record SecretEvent(string Id);

                    ValueTask<Result> IConsume<SecretEvent>.ConsumeAsync(
                        ConsumeContext<SecretEvent> context,
                        CancellationToken cancellationToken
                    ) => ValueTask.FromResult(Result.Success);
                }
                """;
        var baseCompilation = GeneratorTestHelper.CreateCompilation(
            "SharedContracts",
            [("BaseEventHost.cs", baseSource)],
            module: ""
        );
        using var baseAssemblyStream = new MemoryStream();
        baseCompilation.Emit(baseAssemblyStream, cancellationToken: AbortToken).Success.Should().BeTrue();
        var baseReference = MetadataReference.CreateFromImage(baseAssemblyStream.ToArray());

        const string consumerSource =
            _Usings
            + """
                using SharedContracts;

                namespace Billing;

                [BusConsumer("billing.secret")]
                public sealed class SecretConsumer : BaseEventHost;
                """;

        // Verify the consumer code itself compiles cleanly against the referenced assembly before generation.
        var inputCompilation = GeneratorTestHelper
            .CreateCompilation("Billing.Consumers", [("Billing.Consumers.cs", consumerSource)], module: "")
            .AddReferences(baseReference);
        inputCompilation
            .GetDiagnostics(AbortToken)
            .Where(d => d.Severity == DiagnosticSeverity.Error)
            .Should()
            .BeEmpty();

        // when
        var driver = GeneratorTestHelper.Run("Billing.Consumers", consumerSource, [baseReference], out _, out _);

        // then
        _Single(driver, "HM007")
            .GetMessage(CultureInfo.InvariantCulture)
            .Should()
            .Contain("BaseEventHost.SecretEvent");
        _ShouldRegisterNothing(driver);
    }

    [Fact]
    public void should_register_one_batch_entry_per_implemented_batch_message_with_one_batch_dispatcher()
    {
        // given
        const string source =
            _Usings
            + """
                namespace Sales;

                public sealed record OrderPlaced(string Id);
                public sealed record OrderCancelled(string Id);
                public sealed record LineAdded(string Sku);

                [BusConsumer("sales.order-projection")]
                public sealed class OrderProjection : IConsumeBatch<OrderPlaced>, IConsumeBatch<OrderCancelled>
                {
                    public ValueTask<Result> ConsumeAsync(ConsumeBatchContext<OrderPlaced> context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
                    public ValueTask<Result> ConsumeAsync(ConsumeBatchContext<OrderCancelled> context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
                }

                [QueueConsumer("sales.line-import")]
                public sealed class LineImport : IConsumeBatch<LineAdded>
                {
                    public ValueTask<Result> ConsumeAsync(ConsumeBatchContext<LineAdded> context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
                }
                """;

        // when
        var generated = _GenerateClean(source);

        // then
        _RegistrationLines(generated)
            .Should()
            .Equal(
                "catalog.AddBusBatchConsumer<global::Sales.OrderProjection, global::Sales.OrderCancelled>(\"sales.order-projection\", everyInstance: false, dispatch: DispatchBatch_Sales_OrderProjection);",
                "catalog.AddBusBatchConsumer<global::Sales.OrderProjection, global::Sales.OrderPlaced>(\"sales.order-projection\", everyInstance: false, dispatch: DispatchBatch_Sales_OrderProjection);",
                "catalog.AddQueueBatchConsumer<global::Sales.LineImport, global::Sales.LineAdded>(\"sales.line-import\", dispatch: DispatchBatch_Sales_LineImport);"
            );
        generated
            .Should()
            .Contain("case global::Headless.Messaging.ConsumeBatchContext<global::Sales.OrderPlaced> typed:")
            .And.Contain("case global::Headless.Messaging.ConsumeBatchContext<global::Sales.OrderCancelled> typed:")
            .And.NotContain("Dispatch_Sales_");
    }

    [Fact]
    public void should_fail_a_class_that_implements_both_a_consume_and_a_batch_consume_interface()
    {
        // given
        const string source =
            _Usings
            + """
                namespace Sales;

                public sealed record OrderPlaced(string Id);
                public sealed record LineAdded(string Sku);

                [BusConsumer("sales.order-projection")]
                public sealed class OrderProjection : IConsume<OrderPlaced>, IConsumeBatch<LineAdded>
                {
                    public ValueTask<Result> ConsumeAsync(ConsumeContext<OrderPlaced> context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
                    public ValueTask<Result> ConsumeAsync(ConsumeBatchContext<LineAdded> context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
                }
                """;

        // when
        var driver = GeneratorTestHelper.Run(source);

        // then
        var diagnostic = _Single(driver, "HM015");
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Error);
        diagnostic.GetMessage(CultureInfo.InvariantCulture).Should().Contain("OrderProjection");
        _Text(diagnostic).Should().Be("BusConsumer(\"sales.order-projection\")");
        GeneratorTestHelper.GeneratorDiagnostics(driver).Should().ContainSingle();
        _ShouldRegisterNothing(driver);
    }

    [Fact]
    public void should_fail_a_class_that_implements_both_a_responder_and_a_batch_consume_interface()
    {
        // given
        const string source =
            _Usings
            + """
                namespace Pricing;

                public sealed record LineAdded(string Sku);
                public sealed record GetQuote(string Sku);
                public sealed record Quote(decimal Price);

                [QueueConsumer("pricing.mixed-responder")]
                public sealed class MixedResponder : IConsumeBatch<LineAdded>, IRespond<GetQuote, Quote>
                {
                    public ValueTask<Result> ConsumeAsync(ConsumeBatchContext<LineAdded> context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
                    public ValueTask<Result<Quote>> RespondAsync(ConsumeContext<GetQuote> context, CancellationToken cancellationToken) =>
                        new(new Quote(1m));
                }
                """;

        // when
        var driver = GeneratorTestHelper.Run(source);

        // then
        var diagnostic = _Single(driver, "HM015");
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Error);
        diagnostic.GetMessage(CultureInfo.InvariantCulture).Should().Contain("MixedResponder");
        _Text(diagnostic).Should().Be("QueueConsumer(\"pricing.mixed-responder\")");
        GeneratorTestHelper.GeneratorDiagnostics(driver).Should().ContainSingle();
        _ShouldRegisterNothing(driver);
    }

    [Fact]
    public void should_fail_a_class_that_batch_consumes_and_responds_to_the_same_message()
    {
        // given
        const string source =
            _Usings
            + """
                namespace Pricing;

                public sealed record GetQuote(string Sku);
                public sealed record Quote(decimal Price);

                [QueueConsumer("pricing.get-quote")]
                public sealed class GetQuoteBatchResponder : IConsumeBatch<GetQuote>, IRespond<GetQuote, Quote>
                {
                    public ValueTask<Result> ConsumeAsync(ConsumeBatchContext<GetQuote> context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
                    public ValueTask<Result<Quote>> RespondAsync(ConsumeContext<GetQuote> context, CancellationToken cancellationToken) =>
                        new(new Quote(1m));
                }
                """;

        // when
        var driver = GeneratorTestHelper.Run(source);

        // then
        var mixed = _Single(driver, "HM015");
        mixed.Severity.Should().Be(DiagnosticSeverity.Error);
        var collision = _Single(driver, "HM012");
        collision.Severity.Should().Be(DiagnosticSeverity.Error);
        collision
            .GetMessage(CultureInfo.InvariantCulture)
            .Should()
            .Contain("GetQuoteBatchResponder")
            .And.Contain("Pricing.GetQuote");
        _ShouldRegisterNothing(driver);
    }

    [Fact]
    public void should_fail_a_second_queue_consumer_for_a_message_that_has_a_queue_batch_consumer()
    {
        // given
        const string source =
            _Usings
            + """
                namespace Sales;

                public sealed record LineAdded(string Sku);

                [QueueConsumer("sales.line-import")]
                public sealed class LineImport : IConsumeBatch<LineAdded>
                {
                    public ValueTask<Result> ConsumeAsync(ConsumeBatchContext<LineAdded> context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
                }

                [QueueConsumer("sales.line-audit")]
                public sealed class LineAudit : IConsume<LineAdded>
                {
                    public ValueTask<Result> ConsumeAsync(ConsumeContext<LineAdded> context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
                }
                """;

        // when
        var driver = GeneratorTestHelper.Run(source);

        // then
        _Single(driver, "HM004").GetMessage(CultureInfo.InvariantCulture).Should().Contain("Sales.LineAdded");
        _ShouldRegisterNothing(driver);
    }

    [Fact]
    public void should_emit_nothing_for_an_assembly_without_consumers()
    {
        // when
        var driver = GeneratorTestHelper.Run(_Usings + "namespace Billing; public sealed class Plain;");

        // then
        Tests.GeneratorTestHelper.HintNames(driver).Should().Equal("AppModule.g.cs");
        GeneratorTestHelper.GeneratorDiagnostics(driver).Should().BeEmpty();
    }

    [Fact]
    public void should_register_nothing_and_report_no_rule_when_the_project_declares_no_module()
    {
        // given - a consumer class that breaks HM001
        var compilation = GeneratorTestHelper.CreateCompilation(
            "Billing",
            [("Billing.cs", _Usings + """[BusConsumer("billing.plain")] public sealed class Plain;""")],
            module: ""
        );

        // when
        var driver = Tests.GeneratorTestHelper.Run(compilation, out _);

        // then
        driver.GetRunResult().GeneratedTrees.Should().BeEmpty();
        GeneratorTestHelper.GeneratorDiagnostics(driver).Should().BeEmpty();
    }

    [Fact]
    public void should_register_a_consumer_whose_dependency_does_not_exist_yet()
    {
        // given - a type another source generator writes, which this one cannot see
        const string source =
            _Usings
            + """
                namespace Billing;

                public sealed record InvoiceIssued(string Number);

                [BusConsumer("billing.projection")]
                public sealed class Projection(Generated.Clock clock) : IConsume<InvoiceIssued>
                {
                    public ValueTask<Result> ConsumeAsync(ConsumeContext<InvoiceIssued> context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
                }
                """;

        // when
        var driver = GeneratorTestHelper.Run(source);

        // then
        GeneratorTestHelper.GeneratorDiagnostics(driver).Should().BeEmpty();
        string.Join('\n', driver.GetRunResult().GeneratedTrees).Should().Contain("Billing.Projection");
    }

    [Fact]
    public void should_expand_named_value_tuples_in_consumer_facts_request_calls_and_duplicate_checks()
    {
        // given — consumer, responder, and request call using named ValueTuples with different element names
        const string source =
            _Usings
            + """
                using System.Collections.Generic;

                namespace Billing;

                public sealed record GetUsers;

                public static class Topics
                {
                    public static readonly CommittedTopic<List<(int Id, string Name)>> Users =
                        new("billing.users");
                    public static readonly SignalTopic<GetUsers> GetUsers =
                        new("billing.get-users");
                }

                [BusConsumer("billing.users-consumer")]
                public sealed class UsersConsumer : IConsume<List<(int Id, string Name)>>
                {
                    public ValueTask<Result> ConsumeAsync(
                        ConsumeContext<List<(int Id, string Name)>> context,
                        CancellationToken cancellationToken
                    ) => ValueTask.FromResult(Result.Success);
                }

                [QueueConsumer("billing.users-responder")]
                public sealed class UsersResponder : IRespond<GetUsers, List<(int Id, string Name)>>
                {
                    public ValueTask<Result<List<(int Id, string Name)>>> RespondAsync(
                        ConsumeContext<GetUsers> context,
                        CancellationToken cancellationToken
                    ) => ValueTask.FromResult<Result<List<(int Id, string Name)>>>(new List<(int Id, string Name)>());
                }

                public static class Caller
                {
                    public static Task CallAsync(IRequestClient client, CancellationToken ct) =>
                        client.RequestAsync<GetUsers, List<(int UserId, string FullName)>>(
                            Topics.GetUsers,
                            new GetUsers(),
                            cancellationToken: ct
                        );
                }
                """;

        // when
        var driver = GeneratorTestHelper.Run(source, out var compilationDiagnostics);

        // then — Facts.g.cs compiles cleanly (no tuple element names inside typeof) and no false HM014
        GeneratorTestHelper.GeneratorDiagnostics(driver).Should().BeEmpty();
        Tests.GeneratorTestHelper.Errors(compilationDiagnostics).Should().BeEmpty();

        // and — two queue consumers handling the same tuple type with different element names trigger HM004
        const string duplicateSource =
            _Usings
            + """
                namespace Billing;

                [QueueConsumer("billing.first")]
                public sealed class FirstConsumer : IConsume<(int Id, string Name)>
                {
                    public ValueTask<Result> ConsumeAsync(
                        ConsumeContext<(int Id, string Name)> context,
                        CancellationToken cancellationToken
                    ) => ValueTask.FromResult(Result.Success);
                }

                [QueueConsumer("billing.second")]
                public sealed class SecondConsumer : IConsume<(int UserId, string FullName)>
                {
                    public ValueTask<Result> ConsumeAsync(
                        ConsumeContext<(int UserId, string FullName)> context,
                        CancellationToken cancellationToken
                    ) => ValueTask.FromResult(Result.Success);
                }
                """;

        var duplicateDriver = GeneratorTestHelper.Run(duplicateSource, out _);
        _Single(duplicateDriver, "HM004");
    }

    [Fact]
    public void should_keep_the_id_of_every_messaging_rule()
    {
        typeof(DiagnosticDescriptors)
            .GetFields(BindingFlags.Public | BindingFlags.Static)
            .Select(field => field.GetValue(null))
            .OfType<DiagnosticDescriptor>()
            .Select(descriptor => descriptor.Id)
            .Should()
            .BeEquivalentTo([
                .. Enumerable.Range(1, 15).Select(number => $"HM{number:000}"),
                "HA030",
                "HA031",
                "HA032",
            ]);
    }

    private static string _GenerateClean(string source)
    {
        var driver = GeneratorTestHelper.Run(source, out var diagnostics);
        diagnostics.Should().NotContain(diagnostic => diagnostic.Severity >= DiagnosticSeverity.Warning);
        return GeneratorTestHelper.Source(driver);
    }

    private static string[] _RegistrationLines(string generated) => GeneratorTestHelper.RegistrationLines(generated);

    /// <summary>
    /// The module exists, so the host's <c>AddModule&lt;AppModule&gt;()</c> compiles and the rule is the only error to fix.
    /// </summary>
    private static void _ShouldRegisterNothing(GeneratorDriver driver) =>
        _RegistrationLines(GeneratorTestHelper.Source(driver)).Should().BeEmpty();

    private static Diagnostic _Single(GeneratorDriver driver, string id) =>
        GeneratorTestHelper.GeneratorDiagnostics(driver).Should().ContainSingle(x => x.Id == id).Which;

    private static string _Text(Diagnostic diagnostic) =>
        diagnostic.Location.SourceTree!.GetText().ToString(diagnostic.Location.SourceSpan);
}
