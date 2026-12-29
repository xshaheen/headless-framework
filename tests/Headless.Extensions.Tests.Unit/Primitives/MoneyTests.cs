// Copyright (c) Mahmoud Shaheen. All rights reserved.

#pragma warning disable MA0011 // Use IFormatProvider - testing parameterless ToString()

using Headless.Primitives;

namespace Tests.Primitives;

public sealed class MoneyTests
{
    #region Construction & Properties

    [Fact]
    public void should_store_amount_and_currency_code()
    {
        var money = new Money(100.50m, "USD");

        money.Amount.Should().Be(100.50m);
        money.CurrencyCode.Should().Be("USD");
    }

    [Theory]
    [InlineData(null, typeof(ArgumentNullException))]
    [InlineData("   ", typeof(ArgumentException))]
    public void should_throw_when_currency_code_is_null_or_whitespace(string? currencyCode, Type expectedException)
    {
        var action = () => new Money(100m, currencyCode!);

        action.Should().Throw<Exception>().Which.Should().BeOfType(expectedException);
    }

    [Fact]
    public void should_provide_zero_static_instances()
    {
        Money.ZeroEgp.Amount.Should().Be(0m);
        Money.ZeroEgp.CurrencyCode.Should().Be("EGP");
        Money.ZeroUsd.Amount.Should().Be(0m);
        Money.ZeroUsd.CurrencyCode.Should().Be("USD");
    }

    #endregion

    #region Equality

    public static readonly TheoryData<decimal, string, decimal, string, bool> EqualityData = new()
    {
        { 100m, "USD", 100m, "USD", true },
        { 100m, "USD", 200m, "USD", false },
        { 100m, "USD", 100m, "EUR", false },
    };

    [Theory]
    [MemberData(nameof(EqualityData))]
    public void should_evaluate_equality_and_hash_code(
        decimal leftAmount,
        string leftCode,
        decimal rightAmount,
        string rightCode,
        bool expectedEqual
    )
    {
        var left = new Money(leftAmount, leftCode);
        var right = new Money(rightAmount, rightCode);

        left.Equals(right).Should().Be(expectedEqual);
        (left == right).Should().Be(expectedEqual);
        (left != right).Should().Be(!expectedEqual);

        if (expectedEqual)
        {
            left.GetHashCode().Should().Be(right.GetHashCode());
        }
    }

    [Theory]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(false, false, true)]
    public void should_handle_null_operands_in_equality(bool leftHasValue, bool rightHasValue, bool expectedEqual)
    {
        var left = leftHasValue ? new Money(100m, "USD") : null;
        var right = rightHasValue ? new Money(100m, "USD") : null;

        (left == right).Should().Be(expectedEqual);
        (left != right).Should().Be(!expectedEqual);

        if (left is not null && right is null)
        {
            left.Equals(null).Should().BeFalse();
        }
    }

    #endregion

    #region Comparison

    public static readonly TheoryData<decimal, string, decimal?, string?, int> CompareToData = new()
    {
        { 100m, "USD", 100m, "USD", 0 },
        { 200m, "USD", 100m, "USD", 1 },
        { 100m, "USD", 200m, "USD", -1 },
        { 100m, "USD", null, null, 1 },
        // Total ordering across currencies: EUR sorts before USD ordinally, regardless of amount.
        { 1000m, "EUR", 1m, "USD", -1 },
        { 1m, "USD", 1000m, "EUR", 1 },
    };

    [Theory]
    [MemberData(nameof(CompareToData))]
    public void should_compare_money_values(
        decimal leftAmount,
        string leftCode,
        decimal? rightAmount,
        string? rightCode,
        int expectedSign
    )
    {
        var left = new Money(leftAmount, leftCode);
        var right = rightAmount.HasValue ? new Money(rightAmount.Value, rightCode!) : null;

        Math.Sign(left.CompareTo(right)).Should().Be(expectedSign);
    }

    [Fact]
    public void should_not_throw_for_mixed_currency_codes_when_sort()
    {
        // Total ordering keeps Sort safe; result is grouped by code then ascending amount.
        var list = new List<Money> { new(5m, "USD"), new(10m, "EUR"), new(1m, "USD"), new(2m, "EUR") };

        var sort = () => list.Sort();

        sort.Should().NotThrow();
        list.Select(static c => c.ToString()).Should().ContainInOrder("2EUR", "10EUR", "1USD", "5USD");
    }

    [Fact]
    public void should_compare_amounts_when_compare_to_decimal_or_boxed_decimal()
    {
        var money = new Money(100m, "USD");

        money.CompareTo(50m).Should().BePositive();
        money.CompareTo(100m).Should().Be(0);
        money.CompareTo(150m).Should().BeNegative();
        money.CompareTo((object)50m).Should().BePositive();
    }

    [Fact]
    public void should_throw_for_invalid_type_when_compare_to_object()
    {
        var money = new Money(100m, "USD");

        var action = () => money.CompareTo("invalid");

        action.Should().Throw<ArgumentException>();
    }

    #endregion

    #region Comparison Operators

    public static readonly TheoryData<decimal, decimal, bool, bool, bool, bool> ComparisonOperatorData = new()
    {
        { 200m, 100m, true, false, true, false },
        { 100m, 200m, false, true, false, true },
        { 200m, 200m, false, false, true, true },
    };

    [Theory]
    [MemberData(nameof(ComparisonOperatorData))]
    public void should_evaluate_money_comparison_operators(
        decimal leftAmount,
        decimal rightAmount,
        bool expectedGreater,
        bool expectedLess,
        bool expectedGreaterOrEqual,
        bool expectedLessOrEqual
    )
    {
        var left = new Money(leftAmount, "USD");
        var right = new Money(rightAmount, "USD");

        (left > right).Should().Be(expectedGreater);
        (left < right).Should().Be(expectedLess);
        (left >= right).Should().Be(expectedGreaterOrEqual);
        (left <= right).Should().Be(expectedLessOrEqual);
    }

    [Fact]
    public void should_work_when_decimal_comparison_operators()
    {
        var money = new Money(100m, "USD");

        (money > 50m).Should().BeTrue();
        (money < 150m).Should().BeTrue();
        (money >= 100m).Should().BeTrue();
        (money <= 100m).Should().BeTrue();
        (50m < money).Should().BeTrue();
        (150m > money).Should().BeTrue();
        (100m >= money).Should().BeTrue();
        (100m <= money).Should().BeTrue();
    }

    [Fact]
    public void should_handle_null_operands_consistently_with_compare_to_in_comparison_operators()
    {
        var money = new Money(100m, "USD");
        Money? absentLeft = null;
        Money? absentRight = null;

        (absentLeft < money).Should().BeTrue();
        (absentLeft <= money).Should().BeTrue();
        (absentLeft > money).Should().BeFalse();
        (absentLeft >= money).Should().BeFalse();
        (money > absentRight).Should().BeTrue();
        (money >= absentRight).Should().BeTrue();
        (money < absentRight).Should().BeFalse();
        (money <= absentRight).Should().BeFalse();
        (absentLeft < absentRight).Should().BeFalse();
        (absentLeft <= absentRight).Should().BeTrue();
        (absentLeft > absentRight).Should().BeFalse();
        (absentLeft >= absentRight).Should().BeTrue();
    }

    [Fact]
    public void should_throw_argument_null_exception_for_null_operands_in_math_operators()
    {
        var money = new Money(100m, "USD");

        FluentActions.Invoking(() => money + null!).Should().Throw<ArgumentNullException>().WithParameterName("right");
        FluentActions.Invoking(() => null! + money).Should().Throw<ArgumentNullException>().WithParameterName("left");
        FluentActions.Invoking(() => money - null!).Should().Throw<ArgumentNullException>().WithParameterName("right");
        FluentActions.Invoking(() => null! - money).Should().Throw<ArgumentNullException>().WithParameterName("left");
        FluentActions
            .Invoking(() => (Money)null! * 2m)
            .Should()
            .Throw<ArgumentNullException>()
            .WithParameterName("left");
        FluentActions
            .Invoking(() => 2m * (Money)null!)
            .Should()
            .Throw<ArgumentNullException>()
            .WithParameterName("right");
        FluentActions
            .Invoking(() => (Money)null! / 2m)
            .Should()
            .Throw<ArgumentNullException>()
            .WithParameterName("left");
        FluentActions
            .Invoking(() => Money.Multiply(null!, 2m))
            .Should()
            .Throw<ArgumentNullException>()
            .WithParameterName("currency");
        FluentActions
            .Invoking(() => Money.Divide(null!, 2m))
            .Should()
            .Throw<ArgumentNullException>()
            .WithParameterName("currency");
    }

    #endregion

    #region Math Operators

    public static readonly TheoryData<string, decimal, decimal, decimal> AddSubtractData = new()
    {
        { "+", 100m, 50m, 150m },
        { "add", 100m, 50m, 150m },
        { "-", 100m, 30m, 70m },
        { "subtract", 100m, 30m, 70m },
    };

    [Theory]
    [MemberData(nameof(AddSubtractData))]
    public void should_add_and_subtract_same_currency_amounts(
        string op,
        decimal leftAmount,
        decimal rightAmount,
        decimal expectedAmount
    )
    {
        var left = new Money(leftAmount, "USD");
        var right = new Money(rightAmount, "USD");

        var result = op switch
        {
            "+" => left + right,
            "add" => Money.Add(left, right),
            "-" => left - right,
            "subtract" => Money.Subtract(left, right),
            _ => throw new ArgumentOutOfRangeException(nameof(op), op, null),
        };

        result.Amount.Should().Be(expectedAmount);
        result.CurrencyCode.Should().Be("USD");
    }

    [Theory]
    [InlineData("+")]
    [InlineData("-")]
    public void should_throw_for_different_currencies_when_adding_or_subtracting(string op)
    {
        var usd = new Money(100m, "USD");
        var eur = new Money(50m, "EUR");

        Func<Money> action = op switch
        {
            "+" => () => usd + eur,
            "-" => () => usd - eur,
            _ => throw new ArgumentOutOfRangeException(nameof(op), op, null),
        };

        action.Should().Throw<InvalidOperationException>().WithMessage("*different currency codes*");
    }

    public static readonly TheoryData<string, decimal, decimal, MidpointRounding?, decimal> ScaleData = new()
    {
        { "*", 10m, 5m, null, 50m },
        // 10.005 * 1 sits at the cent midpoint and rounds to even (10.00).
        { "multiply", 10.005m, 1m, null, 10.00m },
        { "multiply", 10.005m, 1m, MidpointRounding.AwayFromZero, 10.01m },
        { "/", 100m, 4m, null, 25m },
        // 10 / 3 = 3.3333... rounds to two decimals.
        { "/", 10m, 3m, null, 3.33m },
        // 2 / 3 = 0.6666... truncates toward zero at the cent scale.
        { "divide", 2m, 3m, MidpointRounding.ToZero, 0.66m },
    };

    [Theory]
    [MemberData(nameof(ScaleData))]
    public void should_scale_and_round_when_multiplying_or_dividing(
        string op,
        decimal amount,
        decimal factor,
        MidpointRounding? rounding,
        decimal expectedAmount
    )
    {
        var money = new Money(amount, "USD");

        var result = (op, rounding) switch
        {
            ("*", null) => money * factor,
            ("multiply", null) => Money.Multiply(money, factor),
            ("multiply", { } mode) => Money.Multiply(money, factor, mode),
            ("/", null) => money / factor,
            ("divide", { } mode) => Money.Divide(money, factor, mode),
            _ => throw new ArgumentOutOfRangeException(nameof(op), op, null),
        };

        result.Amount.Should().Be(expectedAmount);
        result.CurrencyCode.Should().Be("USD");
    }

    [Fact]
    public void should_throw_when_division_by_zero()
    {
        var money = new Money(100m, "USD");

        var action = () => money / 0m;

        action.Should().Throw<DivideByZeroException>();
    }

    #endregion

    #region Parsing

    public static readonly TheoryData<string, decimal, string> ValidTryParseData = new()
    {
        { "100USD", 100m, "USD" },
        { "100.5USD", 100.5m, "USD" },
        { "-100USD", -100m, "USD" },
        // Trailing letter run "USD" is the code; "1E5" parses as the amount (100000).
        { "1E5USD", 100_000m, "USD" },
    };

    [Theory]
    [MemberData(nameof(ValidTryParseData))]
    public void should_parse_valid_input_when_try_parse(string input, decimal expectedAmount, string expectedCode)
    {
        var success = Money.TryParse(input, CultureInfo.InvariantCulture, out var result);

        success.Should().BeTrue();
        result.Should().NotBeNull();
        result!.Amount.Should().Be(expectedAmount);
        result.CurrencyCode.Should().Be(expectedCode);
    }

    [Theory]
    [InlineData("10.5.5USD")]
    [InlineData("100")]
    [InlineData("USD")]
    public void should_return_false_for_invalid_input_when_try_parse(string input)
    {
        var success = Money.TryParse(input, CultureInfo.InvariantCulture, out var result);

        success.Should().BeFalse();
        result.Should().BeNull();
    }

    [Fact]
    public void should_round_trip_to_string_output_when_try_parse()
    {
        var original = new Money(1234.56m, "EUR");

        var success = Money.TryParse(original.ToString(), CultureInfo.InvariantCulture, out var parsed);

        success.Should().BeTrue();
        parsed.Should().Be(original);
    }

    [Fact]
    public void should_return_currency_for_valid_input_when_parse()
    {
        var result = Money.Parse("100USD", CultureInfo.InvariantCulture);

        result.Amount.Should().Be(100m);
        result.CurrencyCode.Should().Be("USD");
    }

    [Fact]
    public void should_throw_for_input_without_a_currency_code_when_parse()
    {
        var action = () => Money.Parse("100", CultureInfo.InvariantCulture);

        action.Should().Throw<FormatException>();
    }

    #endregion

    #region Formatting

    [Fact]
    public void should_format_amount_and_code_when_to_string()
    {
        var money = new Money(100.5m, "USD");

        money.ToString().Should().Be("100.5USD");
    }

    [Fact]
    public void should_use_provider_when_to_string_with_format_provider()
    {
        var money = new Money(1000.5m, "USD");

        var result = money.ToString(null, CultureInfo.InvariantCulture);

        result.Should().Contain("1000.5");
        result.Should().Contain("USD");
    }

    [Fact]
    public void should_write_to_destination_when_try_format_span()
    {
        var money = new Money(100m, "USD");
        Span<char> destination = stackalloc char[20];

        var success = money.TryFormat(destination, out var charsWritten, default, CultureInfo.InvariantCulture);

        success.Should().BeTrue();
        charsWritten.Should().BePositive();
        destination[..charsWritten].ToString().Should().Be("100USD");
    }

    [Fact]
    public void should_write_to_destination_when_try_format_utf8_span()
    {
        var money = new Money(100m, "USD");
        Span<byte> destination = stackalloc byte[20];

        var success = money.TryFormat(destination, out var bytesWritten, default, CultureInfo.InvariantCulture);

        success.Should().BeTrue();
        bytesWritten.Should().BePositive();
    }

    #endregion
}
