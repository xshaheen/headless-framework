// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Immutable;
using Headless.Testing.Tests;
using Microsoft.CodeAnalysis;

namespace Tests;

public sealed class LoneValidationRuleAnalyzerTests : TestBase
{
    // The shape the catalog generator writes: the attribute is on the outer class, a section is a nested class.
    private const string _Catalog = """
        using Headless.Api;
        using Microsoft.AspNetCore.Http;
        using Microsoft.AspNetCore.Mvc;

        [System.CodeDom.Compiler.GeneratedCode("Headless.Resources.Generator", "1.0.0")]
        public static partial class OrderErrors
        {
            public static ValidationError QuantityTooSmall(int min) =>
                new("order:quantity_too_small", "Order more.", ("min", min));

            public static ConflictError Closed() => new("order:closed", "The order is closed.");

            public static class Coupon
            {
                public static ValidationError Expired() => new("order:coupon_expired", "The coupon expired.");
            }

            public static class Codes
            {
                public const string QuantityTooSmall = "order:quantity_too_small";
                public const string Closed = "order:closed";

                public static class Coupon
                {
                    public const string Expired = "order:coupon_expired";
                }
            }
        }

        public static partial class OrderErrors
        {
            public static ValidationError InvalidQuantity() => Error.Validation("quantity", QuantityTooSmall(1));
        }

        """;

    [Theory]
    [InlineData("Result M() => OrderErrors.QuantityTooSmall(1);", "OrderErrors.QuantityTooSmall(...)")]
    [InlineData("Result<int> M() => OrderErrors.QuantityTooSmall(1);", "OrderErrors.QuantityTooSmall(...)")]
    [InlineData("Result M() { return OrderErrors.Coupon.Expired(); }", "Coupon.Expired(...)")]
    [InlineData(
        "async Task<Result> M() { await Task.Yield(); return OrderErrors.Coupon.Expired(); }",
        "Coupon.Expired(...)"
    )]
    [InlineData("Result M() => Result.Failure(OrderErrors.Coupon.Expired());", "Coupon.Expired(...)")]
    [InlineData("Result<int> M() => Result<int>.Failure(OrderErrors.Coupon.Expired());", "Coupon.Expired(...)")]
    [InlineData("void M() { throw OrderErrors.Coupon.Expired(); }", "Coupon.Expired(...)")]
    [InlineData("Exception M() => OrderErrors.Coupon.Expired().ToException();", "Coupon.Expired(...)")]
    [InlineData("IResult M() => OrderErrors.Coupon.Expired().ToHttpResult();", "Coupon.Expired(...)")]
    [InlineData("""Result M() => new ValidationError("order:bad", "Bad.");""", "new ValidationError(...)")]
    [InlineData("""Result M() => OrderErrors.Coupon.Expired().WithParam("unit", "box");""", "Coupon.Expired(...)")]
    [InlineData("""Result M() => OrderErrors.Coupon.Expired() with { Message = "Late." };""", "Coupon.Expired(...)")]
    [InlineData("Result M(bool ok) => ok ? Result.Success : OrderErrors.Coupon.Expired();", "Coupon.Expired(...)")]
    [InlineData(
        "Result M(int n) => n switch { 0 => Result.Success, 1 => OrderErrors.Closed(), _ => OrderErrors.Coupon.Expired() };",
        "Coupon.Expired(...)"
    )]
    public async Task should_report_a_rule_when_it_is_the_whole_answer(string member, string named)
    {
        var diagnostics = await _AnalyzeAsync(member);

        var diagnostic = diagnostics.Should().ContainSingle().Subject;
        diagnostic.Id.Should().Be("HF3007");
        diagnostic
            .GetMessage(CultureInfo.InvariantCulture)
            .Should()
            .StartWith($"'{named}' is one broken rule")
            .And.Contain($"""use Error.Validation("field", {named})""");
    }

    [Fact]
    public async Task should_report_each_arm_when_a_choice_ends_in_two_rules()
    {
        var diagnostics = await _AnalyzeAsync(
            "Result M(bool late) { Error error = OrderErrors.Closed(); return Result.Failure(late ? OrderErrors.Coupon.Expired() : OrderErrors.QuantityTooSmall(1)); }"
        );

        diagnostics.Should().HaveCount(2).And.OnlyContain(diagnostic => diagnostic.Id == "HF3007");
    }

    [Theory]
    [InlineData("""Result M() => Error.Validation("quantity", OrderErrors.QuantityTooSmall(1));""")]
    [InlineData("""void M() { throw Error.Validation("quantity", OrderErrors.QuantityTooSmall(1)); }""")]
    [InlineData("""Result M() => Error.Validation(("quantity", "Order more."));""")]
    [InlineData("""Result M() => ValidationError.FromFields(("quantity", "Order more."));""")]
    [InlineData("Result M() => OrderErrors.InvalidQuantity();")]
    [InlineData("Result M() => OrderErrors.Closed();")]
    [InlineData("ValidationError M() => OrderErrors.QuantityTooSmall(1);")]
    [InlineData("Func<ValidationError> M() => () => OrderErrors.QuantityTooSmall(1);")]
    // Not followed: the guide says so.
    [InlineData("Result M() { var rule = OrderErrors.QuantityTooSmall(1); return rule; }")]
    [InlineData(
        """Result M() => Build(); static ValidationError Build() => Error.Validation(("quantity", "Order more."));"""
    )]
    public async Task should_accept_a_set_another_kind_or_a_rule_on_its_way_to_a_field(string member)
    {
        (await _AnalyzeAsync(member)).Should().BeEmpty();
    }

    private Task<ImmutableArray<Diagnostic>> _AnalyzeAsync(string member)
    {
        return AnalyzerHarness.AnalyzeAsync(
            $$"""
            {{_Catalog}}
            public sealed class Sample
            {
                {{member}}
            }
            """,
            AbortToken
        );
    }
}
