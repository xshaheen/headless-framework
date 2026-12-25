// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.RegularExpressions;
using AwesomeAssertions.Execution;
using Headless.Checks;

namespace Tests;

/// <summary>The failure contract every guard shares: the caller's message wins, and the exception names the argument.</summary>
public sealed class GuardFailureTests
{
    private static readonly int[] _Items = [1, 1, 2];
    private static readonly HashSet<int> _Set = [1, 2];
    private static readonly Regex _Digits = new("^[0-9]+$", RegexOptions.None, TimeSpan.FromSeconds(1));

    private static readonly (string Guard, Action<string?> Call)[] _FailingGuards =
    [
        (nameof(Argument.HasCount), message => Argument.HasCount(_Items, 2, message)),
        (nameof(Argument.HasMinCount), message => Argument.HasMinCount(_Items, 4, message)),
        (nameof(Argument.HasMaxCount), message => Argument.HasMaxCount(_Items, 2, message)),
        (nameof(Argument.HasCountBetween), message => Argument.HasCountBetween(_Items, 4, 5, message)),
        (nameof(Argument.HasNoDuplicates), message => Argument.HasNoDuplicates(_Items, message)),
        (nameof(Argument.IsNotEqualTo), message => Argument.IsNotEqualTo(5, 5, message)),
        (nameof(Argument.IsBitwiseEqualTo), message => Argument.IsBitwiseEqualTo(5, 6, message)),
        ("IsCloseTo, same-type delta", message => Argument.IsCloseTo(5, 10, 2, message)),
        ("IsNotCloseTo, same-type delta", message => Argument.IsNotCloseTo(5, 6, 2, message)),
        ("IsCloseTo, unsigned delta", message => Argument.IsCloseTo(5, 10, 2u, message)),
        ("IsNotCloseTo, unsigned delta", message => Argument.IsNotCloseTo(5, 6, 2u, message)),
        (nameof(Argument.IsInRangeFor), message => Argument.IsInRangeFor(3, 3, message)),
        (nameof(Argument.IsNotEmpty), message => Argument.IsNotEmpty(Guid.Empty, message)),
        (nameof(Argument.IsOneOf), message => Argument.IsOneOf(5, _Set, message)),
        (nameof(Argument.IsZero), message => Argument.IsZero(5, message)),
        (nameof(Argument.IsNotZero), message => Argument.IsNotZero(0, message)),
        (nameof(Argument.IsPositive), message => Argument.IsPositive(-1, message)),
        (nameof(Argument.IsPositiveOrZero), message => Argument.IsPositiveOrZero(-1, message)),
        (nameof(Argument.IsNegative), message => Argument.IsNegative(1, message)),
        (nameof(Argument.IsNegativeOrZero), message => Argument.IsNegativeOrZero(1, message)),
        (nameof(Argument.IsNaN), message => Argument.IsNaN(1d, message)),
        (nameof(Argument.IsNotNaN), message => Argument.IsNotNaN(double.NaN, message)),
        (nameof(Argument.Matches), message => Argument.Matches("abc", _Digits, message)),
        (nameof(Argument.StartsWith), message => Argument.StartsWith("abc", "x", message: message)),
        (nameof(Argument.EndsWith), message => Argument.EndsWith("abc", "x", message: message)),
        (nameof(Argument.Contains), message => Argument.Contains("abc", "x", message: message)),
        (nameof(Argument.HasNoSurroundingWhiteSpace), message => Argument.HasNoSurroundingWhiteSpace(" abc", message)),
        (nameof(Argument.HasLength), message => Argument.HasLength("abc", 4, message)),
        (nameof(Argument.HasMinLength), message => Argument.HasMinLength("abc", 4, message)),
        (nameof(Argument.HasMaxLength), message => Argument.HasMaxLength("abc", 2, message)),
        (nameof(Argument.HasLengthBetween), message => Argument.HasLengthBetween("abc", 4, 5, message)),
        (nameof(Argument.HasLengthGreaterThan), message => Argument.HasLengthGreaterThan("abc", 3, message)),
        (nameof(Argument.HasLengthLessThan), message => Argument.HasLengthLessThan("abc", 3, message)),
        (nameof(Argument.HasLengthNotEqualTo), message => Argument.HasLengthNotEqualTo("abc", 3, message)),
        (nameof(Argument.IsOfType), message => Argument.IsOfType<int>("abc", message)),
        (nameof(Argument.IsAssignableToType), message => Argument.IsAssignableToType<int>("abc", message)),
        (nameof(Argument.IsNotAssignableToType), message => Argument.IsNotAssignableToType<string>("abc", message)),
    ];

    [Fact]
    public void should_report_the_custom_message_when_the_caller_passes_one()
    {
        using var scope = new AssertionScope();

        foreach (var (guard, call) in _FailingGuards)
        {
            ((Action)(() => call("custom message")))
                .Should()
                .Throw<ArgumentException>(guard)
                .WithMessage("custom message*", guard);
        }
    }

    [Fact]
    public void should_name_the_argument_in_the_default_message_when_the_caller_passes_none()
    {
        using var scope = new AssertionScope();

        foreach (var (guard, call) in _FailingGuards)
        {
            var exception = ((Action)(() => call(null))).Should().Throw<ArgumentException>(guard).Which;

            exception.ParamName.Should().NotBeNullOrEmpty(guard);
            // ArgumentException itself appends the name in single quotes; double quotes come only from the guard's text.
            exception.Message.Should().Contain($"\"{exception.ParamName}\"", guard);
        }
    }

    [Fact]
    public void should_name_the_null_argument_when_a_guard_receives_null()
    {
        const string? text = null;
        const IReadOnlyCollection<string?>? strings = null;
        const IEnumerable<int>? sequence = null;
        const IReadOnlyCollection<int>? collection = null;

        (string ParamName, Action Call)[] calls =
        [
            (nameof(strings), () => Argument.HasNoNullOrEmptyElements(strings)),
            (nameof(strings), () => Argument.HasNoNullOrWhiteSpaceElements(strings)),
            (nameof(collection), () => Argument.HasMinCount(collection, 1)),
            (nameof(collection), () => Argument.HasMaxCount(collection, 1)),
            (nameof(collection), () => Argument.HasCountBetween(collection, 1, 2)),
            (nameof(sequence), () => Argument.HasCount(sequence, 1)),
            (nameof(sequence), () => Argument.HasMinCount(sequence, 1)),
            (nameof(sequence), () => Argument.HasMaxCount(sequence, 1)),
            (nameof(sequence), () => Argument.HasCountBetween(sequence, 1, 2)),
            (nameof(sequence), () => Argument.HasNoDuplicates(sequence)),
            (nameof(text), () => Argument.HasMinLength(text, 1)),
            (nameof(text), () => Argument.HasMaxLength(text, 1)),
            (nameof(text), () => Argument.HasLengthBetween(text, 1, 2)),
            ("comparer", () => Argument.IsNotEqualTo(1, 2, comparer: null!)),
            ("pattern", () => Argument.Matches("abc", pattern: null!)),
            ("prefix", () => Argument.StartsWith("abc", prefix: null!)),
            ("suffix", () => Argument.EndsWith("abc", suffix: null!)),
            ("substring", () => Argument.Contains("abc", substring: null!)),
        ];

        using var scope = new AssertionScope();

        foreach (var (paramName, call) in calls)
        {
            call.Should().ThrowExactly<ArgumentNullException>().WithParameterName(paramName);
        }
    }
}
