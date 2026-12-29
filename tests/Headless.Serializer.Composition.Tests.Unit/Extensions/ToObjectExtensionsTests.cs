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

    [Fact]
    public void should_convert_json_sources_to_string_consistently()
    {
        var element = JsonSerializer.Deserialize<JsonElement>("\"hello\"");
        using var document = JsonDocument.Parse("\"hello\"");
        var node = JsonNode.Parse("\"hello\"");
        var nullElement = JsonSerializer.Deserialize<JsonElement>("null");
        using var nullDocument = JsonDocument.Parse("null");

        element.To<string>().Should().Be("hello");
        document.To<string>().Should().Be("hello");
        node.To<string>().Should().Be("hello");
        nullElement.To<string>().Should().BeNull();
        nullDocument.To<string>().Should().BeNull();
    }

    [Theory]
    [InlineData("42")]
    [InlineData("1.50")]
    [InlineData("true")]
    [InlineData("""{"name":"a"}""")]
    [InlineData("[1,2]")]
    public void should_give_the_json_text_of_a_value_that_is_not_a_string(string json)
    {
        using var document = JsonDocument.Parse(json);

        document.RootElement.To<string>().Should().Be(json);
        document.To<string>().Should().Be(json);
        JsonNode.Parse(json).To<string>().Should().Be(json);
    }

    [Fact]
    public void should_return_default_for_an_element_without_a_value()
    {
        default(JsonElement).To<string>().Should().BeNull();
        default(JsonElement).To<Guid?>().Should().BeNull();
        default(JsonElement).To<TestClass>().Should().BeNull();
    }

    [Fact]
    public void should_convert_json_sources_to_guid_consistently()
    {
        var expected = new Guid("2260afec-bbfd-42d4-a91a-dcb11e09b17f");
        const string json = "\"2260afec-bbfd-42d4-a91a-dcb11e09b17f\"";
        var element = JsonSerializer.Deserialize<JsonElement>(json);
        using var document = JsonDocument.Parse(json);
        var node = JsonNode.Parse(json);
        var nullElement = JsonSerializer.Deserialize<JsonElement>("null");
        using var nullDocument = JsonDocument.Parse("null");

        element.To<Guid>().Should().Be(expected);
        document.To<Guid>().Should().Be(expected);
        node.To<Guid>().Should().Be(expected);
        element.To<Guid?>().Should().Be(expected);
        document.To<Guid?>().Should().Be(expected);
        node.To<Guid?>().Should().Be(expected);
        nullElement.To<Guid?>().Should().BeNull();
        nullDocument.To<Guid?>().Should().BeNull();
    }

    [Theory]
    [InlineData("N")]
    [InlineData("D")]
    [InlineData("B")]
    [InlineData("P")]
    [InlineData("X")]
    public void should_read_a_guid_from_json_in_every_standard_format(string format)
    {
        var expected = new Guid("2260afec-bbfd-42d4-a91a-dcb11e09b17f");
        var json = JsonSerializer.Serialize(expected.ToString(format, CultureInfo.InvariantCulture));
        using var document = JsonDocument.Parse(json);

        document.RootElement.To<Guid>().Should().Be(expected);
        document.To<Guid>().Should().Be(expected);
        JsonNode.Parse(json).To<Guid>().Should().Be(expected);
    }

    [Fact]
    public void should_read_a_guid_a_json_node_holds_as_a_guid()
    {
        var expected = new Guid("2260afec-bbfd-42d4-a91a-dcb11e09b17f");
        JsonNode node = JsonValue.Create(expected);

        node.To<Guid>().Should().Be(expected);
        node.To<string>().Should().Be("2260afec-bbfd-42d4-a91a-dcb11e09b17f");
    }

    [Fact]
    public void should_convert_json_sources_to_enum_using_options_consistently()
    {
        var snakeCaseOptions = JsonConstants.CreateInternalJsonOptions(JsonNamingPolicy.SnakeCaseLower);

        var snakeElement = JsonSerializer.Deserialize<JsonElement>("\"in_progress\"");
        using var snakeDocument = JsonDocument.Parse("\"in_progress\"");
        var snakeNode = JsonNode.Parse("\"in_progress\"");

        var aliasElement = JsonSerializer.Deserialize<JsonElement>("\"custom_done\"");
        using var aliasDocument = JsonDocument.Parse("\"custom_done\"");
        var aliasNode = JsonNode.Parse("\"custom_done\"");

        var defaultElement = JsonSerializer.Deserialize<JsonElement>("\"value2\"");
        using var defaultDocument = JsonDocument.Parse("\"value2\"");
        var defaultNode = JsonNode.Parse("\"value2\"");

        var nullElement = JsonSerializer.Deserialize<JsonElement>("null");
        using var nullDocument = JsonDocument.Parse("null");

        snakeElement.To<WorkState>(snakeCaseOptions).Should().Be(WorkState.InProgress);
        snakeDocument.To<WorkState>(snakeCaseOptions).Should().Be(WorkState.InProgress);
        snakeNode.To<WorkState>(snakeCaseOptions).Should().Be(WorkState.InProgress);

        aliasElement.To<WorkState>(snakeCaseOptions).Should().Be(WorkState.Done);
        aliasDocument.To<WorkState>(snakeCaseOptions).Should().Be(WorkState.Done);
        aliasNode.To<WorkState>(snakeCaseOptions).Should().Be(WorkState.Done);

        defaultElement.To<TestEnum>().Should().Be(TestEnum.Value2);
        defaultDocument.To<TestEnum>().Should().Be(TestEnum.Value2);
        defaultNode.To<TestEnum>().Should().Be(TestEnum.Value2);
        JsonNode.Parse("\"Value2\"").To<TestEnum>().Should().Be(TestEnum.Value2);

        nullElement.To<WorkState?>(snakeCaseOptions).Should().BeNull();
        nullDocument.To<WorkState?>(snakeCaseOptions).Should().BeNull();
    }

    [Fact]
    public void should_convert_negative_number_to_enum_and_string_under_unicode_minus_culture()
    {
        // sv-SE formats negative numbers with Unicode minus U+2212 rather than ASCII '-'
        var previousCulture = CultureInfo.CurrentCulture;
        var previousUiCulture = CultureInfo.CurrentUICulture;

        try
        {
            var swedish = CultureInfo.GetCultureInfo("sv-SE");
            CultureInfo.CurrentCulture = swedish;
            CultureInfo.CurrentUICulture = swedish;

            (-1).To<SignedState>().Should().Be(SignedState.Failed);
            (-1).To<SignedState?>().Should().Be(SignedState.Failed);
            (-1).To<string>().Should().Be("-1");
        }
        finally
        {
            CultureInfo.CurrentCulture = previousCulture;
            CultureInfo.CurrentUICulture = previousUiCulture;
        }
    }

    private enum SignedState
    {
        Failed = -1,
        Ok = 0,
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

    private enum WorkState
    {
        Pending,
        InProgress,

        [JsonStringEnumMemberName("custom_done")]
        Done,
    }
}
