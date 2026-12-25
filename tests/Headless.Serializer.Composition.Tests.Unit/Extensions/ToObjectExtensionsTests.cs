// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json.Nodes;
using Headless.Serializer;

namespace Tests.Extensions;

public sealed class ToObjectExtensionsTests
{
    [Theory]
    [InlineData("-1", -1)]
    [InlineData("0", 0)]
    [InlineData("42", 42)]
    public void to_valid_integer_string_returns_integer(string input, int expected)
    {
        input.To<int>().Should().Be(expected);
    }

    [Theory]
    [InlineData("")]
    [InlineData("test")]
    [InlineData("2.0")]
    public void to_invalid_integer_string_throws_format_exception(string input)
    {
        var action = () => input.To<int>();
        action.Should().ThrowExactly<FormatException>();
    }

    [Theory]
    [InlineData("1", 1L)]
    [InlineData("28173829281734", 28173829281734L)]
    public void to_valid_long_string_returns_long(string input, long expected)
    {
        input.To<long>().Should().Be(expected);
    }

    [Theory]
    [InlineData("2.0", 2.0)]
    [InlineData("0.2", 0.2)]
    public void to_valid_double_string_returns_double(string input, double expected)
    {
        input.To<double>().Should().Be(expected);
    }

    public static TheoryData<object, decimal> FloatingPointNumbers =>
        new()
        {
            { 0.1d, 0.1m },
            { 0.1f, 0.1m },
            { -2.675d, -2.675m },
            { 1e20d, 100000000000000000000m },
            { 1e-7d, 0.0000001m },
            { 0d, 0m },
            { 9.99d, 9.99m },
            { 0.1d + 0.2d, 0.30000000000000004m },
            { 123456.123456d, 123456.123456m },
            { 1234567.1234567d, 1234567.1234567m },
            { 999999999999999d, 999999999999999m },
            { 9007199254740992d, 9007199254740992m },
        };

    [Theory]
    [MemberData(nameof(FloatingPointNumbers))]
    public void to_decimal_from_a_floating_point_number_returns_what_its_text_spells(object input, decimal expected)
    {
        input.To<decimal>().Should().Be(expected);
        input.To<decimal?>().Should().Be(expected);
    }

    [Fact]
    public void to_decimal_from_any_double_returns_the_digits_and_scale_its_text_spells()
    {
        var random = new Random(1945);

        for (var i = 0; i < 20_000; i++)
        {
            // Half are rounded to a few places, as money is; the other half keep every digit.
            var number = (random.NextDouble() - 0.5) * Math.Pow(10, random.Next(0, 18));
            number = i % 2 == 0 ? Math.Round(number, random.Next(0, 8), MidpointRounding.ToEven) : number;
            var text = number.ToString(CultureInfo.InvariantCulture);
            var expected = decimal.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture);

            // The bits hold the sign and the scale, which decimal equality ignores.
            decimal.GetBits(number.To<decimal>()).Should().Equal(decimal.GetBits(expected), "the text is {0}", text);
        }
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.MaxValue)]
    [InlineData(float.NaN)]
    [InlineData(float.NegativeInfinity)]
    public void to_decimal_from_a_number_no_decimal_can_hold_throws_overflow_exception(object input)
    {
        var action = () => input.To<decimal>();
        action.Should().ThrowExactly<OverflowException>();
    }

    [Theory]
    [InlineData("false", false)]
    [InlineData("True", true)]
    [InlineData("False", false)]
    [InlineData("TrUE", true)]
    public void to_valid_boolean_string_returns_boolean(string input, bool expected)
    {
        input.To<bool>().Should().Be(expected);
    }

    [Theory]
    [InlineData("test")]
    [InlineData("T")]
    [InlineData("F")]
    public void to_invalid_boolean_string_throws_format_exception(string input)
    {
        var action = () => input.To<bool>();
        action.Should().ThrowExactly<FormatException>();
    }

    [Fact]
    public void to_valid_guid_string_returns_guid()
    {
        const string guidString = "2260AFEC-BBFD-42D4-A91A-DCB11E09B17F";
        var expected = new Guid(
            0x2260AFEC,
            0xBBFD,
            0x42D4,
            0xA9,
            0x1A,
            0xDC,
            0xB1,
            0x1E,
            0x9,
            0xB1,
            0x7F
        ) /* 2260AFEC-BBFD-42D4-A91A-DCB11E09B17F */
        ;

        guidString.To<Guid>().Should().Be(expected);
    }

    [Fact]
    public void to_json_element_deserializes_correctly()
    {
        var json = JsonSerializer.Serialize(new { Name = "Test", Value = 42 });
        var element = JsonSerializer.Deserialize<JsonElement>(json);

        var result = element.To<TestClass>();

        result.Should().NotBeNull();
        result.Name.Should().Be("Test");
        result.Value.Should().Be(42);
    }

    [Fact]
    public void to_json_node_deserializes_correctly()
    {
        var jsonNode = JsonNode.Parse("""{"Name":"Test", "Value":42}""");

        var result = jsonNode.To<TestClass>();

        result.Should().NotBeNull();
        result.Name.Should().Be("Test");
        result.Value.Should().Be(42);
    }

    [Fact]
    public void to_json_document_deserializes_correctly()
    {
        using var document = JsonDocument.Parse("""{"Name":"Test", "Value":42}""");

        var result = document.To<TestClass>();

        result.Should().NotBeNull();
        result.Name.Should().Be("Test");
        result.Value.Should().Be(42);
    }

    [Fact]
    public void to_null_object_returns_default()
    {
        object? nullObj = null;

        var result = nullObj.To<TestClass>();

        result.Should().BeNull();
    }

    [Fact]
    public void to_enum_parses_correctly()
    {
        const string input = "Value2";

        var result = input.To<TestEnum>();

        result.Should().Be(TestEnum.Value2);
    }

    [Theory]
    [InlineData("InvalidValue")]
    public void to_invalid_enum_throws_argument_exception(string input)
    {
        var action = () => input.To<TestEnum>();

        action.Should().ThrowExactly<ArgumentException>();
    }

    private sealed class TestClass
    {
        public string Name { get; set; } = string.Empty;

        public int Value { get; set; }
    }

    private enum TestEnum
    {
        Value1,
        Value2,
        Value3,
    }
}
