// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Runtime.InteropServices;
using Headless.Checks;

namespace Tests;

public sealed class IsOneOfTests
{
    [Fact]
    public void should_return_argument_when_is_one_of_valid()
    {
        Argument.IsOneOf(5, new List<int> { 1, 2, 5, 7 }).Should().Be(5);
        Argument.IsOneOf(10L, new List<long> { 5L, 10L, 20L }).Should().Be(10L);
        Argument.IsOneOf(1.5m, new List<decimal> { 1.0m, 1.5m, 2.0m }).Should().Be(1.5m);
        Argument.IsOneOf(2.5f, new List<float> { 1.0f, 2.5f, 3.0f }).Should().Be(2.5f);
        Argument.IsOneOf("apple", new List<string> { "apple", "banana", "cherry" }).Should().Be("apple");
        Argument
            .IsOneOf("headless", ["zad", "headless", "storm"], StringComparer.OrdinalIgnoreCase)
            .Should()
            .Be("headless");

        List<string> list = ["zad", "headless"];
        Argument.IsOneOf("HEADLESS", list, StringComparer.OrdinalIgnoreCase).Should().Be("HEADLESS");
    }

    [Fact]
    public void should_throw_when_is_one_of_int_invalid()
    {
        const int argument = 6;
        const string customMessage = $"{nameof(argument)} is not one of below list.";

        ((Action)(() => Argument.IsOneOf(argument, [1, 2, 5, 7])))
            .Should()
            .ThrowExactly<ArgumentException>()
            .WithMessage($"The argument \"argument\"=<{argument}> must be one of [1,2,5,7]. (Parameter 'argument')");

        ((Action)(() => Argument.IsOneOf(argument, [1, 2, 5, 7], customMessage)))
            .Should()
            .ThrowExactly<ArgumentException>()
            .WithMessage($"{customMessage} (Parameter 'argument')");
    }

    [Fact]
    public void should_throw_when_is_one_of_float_invalid()
    {
        const float argument = 4.5f;
        const string customMessage = $"{nameof(argument)} is not one of below list.";
        var validValues = new List<float> { 1.0f, 2.5f, 3.0f };

        ((Action)(() => Argument.IsOneOf(argument, validValues)))
            .Should()
            .ThrowExactly<ArgumentException>()
            .WithMessage("The argument \"argument\"=<4.5> must be one of [1,2.5,3]. (Parameter 'argument')");

        ((Action)(() => Argument.IsOneOf(argument, validValues, null, customMessage)))
            .Should()
            .ThrowExactly<ArgumentException>()
            .WithMessage($"{customMessage} (Parameter 'argument')");
    }

    [Theory]
    [InlineData("zad,headless,storm", "[zad,headless,storm]")]
    [InlineData("1,2,3,4,5", "[1,2,3,4,5]")]
    [InlineData("1,2,3,4,5,6,7,8,9", "[1,2,3,4,5,...]")]
    public void should_throw_when_is_one_of_string_invalid(string csv, string expectedList)
    {
        const string argument = "invalid";
        List<string> values = [.. csv.Split(',')];
        var message = $"The argument \"argument\"=\"invalid\" must be one of {expectedList}. (Parameter 'argument')";

        ((Action)(() => Argument.IsOneOf(argument, values)))
            .Should()
            .ThrowExactly<ArgumentException>()
            .WithMessage(message);
        ((Action)(() => Argument.IsOneOf(argument, CollectionsMarshal.AsSpan(values))))
            .Should()
            .ThrowExactly<ArgumentException>()
            .WithMessage(message);
    }

    [Theory]
    [InlineData("a,b,c,d", "[a,b,c,d]")]
    [InlineData("a,b,c,d,e", "[a,b,c,d,e]")]
    [InlineData("a,b,c,d,e,f", "[a,b,c,d,e,...]")]
    public void is_one_of_readonly_collection_message_formats_and_truncates_at_five_items(
        string csv,
        string expectedList
    )
    {
        const string argument = "invalid";
        IReadOnlyCollection<string> values = csv.Split(',');

        ((Action)(() => Argument.IsOneOf(argument, values)))
            .Should()
            .ThrowExactly<ArgumentException>()
            .WithMessage(
                $"The argument \"argument\"=\"invalid\" must be one of {expectedList}. (Parameter 'argument')"
            );
    }

    [Fact]
    public void should_throw_argument_null_exception_when_values_collection_is_null()
    {
        ((Action)(() => Argument.IsOneOf(1, (HashSet<int>)null!)))
            .Should()
            .ThrowExactly<ArgumentNullException>()
            .WithParameterName("values");
        ((Action)(() => Argument.IsOneOf(1, (List<int>)null!)))
            .Should()
            .ThrowExactly<ArgumentNullException>()
            .WithParameterName("values");
        ((Action)(() => Argument.IsOneOf(1, (IReadOnlyCollection<int>)null!)))
            .Should()
            .ThrowExactly<ArgumentNullException>()
            .WithParameterName("validValues");
    }

    [Fact]
    public void should_format_allowed_values_invariantly_under_comma_decimal_culture()
    {
        var previous = CultureInfo.CurrentCulture;

        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
            const float argument = 4.5f;
            ReadOnlySpan<float> spanValues = [1.0f, 2.5f, 3.0f];
            IReadOnlyCollection<float> collectionValues = [1.0f, 2.5f, 3.0f];

            string? spanMessage = null;

            try
            {
                Argument.IsOneOf(argument, spanValues);
            }
            catch (ArgumentException ex)
            {
                spanMessage = ex.Message;
            }

            spanMessage.Should().Be("The argument \"argument\"=<4.5> must be one of [1,2.5,3]. (Parameter 'argument')");

            ((Action)(() => Argument.IsOneOf(argument, collectionValues)))
                .Should()
                .ThrowExactly<ArgumentException>()
                .WithMessage("The argument \"argument\"=<4.5> must be one of [1,2.5,3]. (Parameter 'argument')");
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }
}
