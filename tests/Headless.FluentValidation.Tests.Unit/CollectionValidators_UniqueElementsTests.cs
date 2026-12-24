// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;
using FluentValidation.TestHelper;

namespace Tests;

public sealed class CollectionValidatorsUniqueElementsTests
{
    private static readonly InlineValidator<Box<IEnumerable<string>?>> _Default =
        ValidatorAssert.Rule<IEnumerable<string>?>(r => r.UniqueElements());

    private static readonly InlineValidator<Box<IEnumerable<string>?>> _IgnoreCase =
        ValidatorAssert.Rule<IEnumerable<string>?>(r => r.UniqueElements(StringComparer.OrdinalIgnoreCase));

    [Theory]
    [InlineData(false, null, true)]
    [InlineData(false, new[] { "a", "b", "c" }, true)]
    [InlineData(false, new[] { "a", "b", "a" }, false)]
    [InlineData(true, new[] { "a", "b", "c" }, true)]
    [InlineData(true, new[] { "a", "b", "A" }, false)]
    public void should_validate_unique_elements(bool ignoreCase, string[]? elements, bool isValid)
    {
        var validator = ignoreCase ? _IgnoreCase : _Default;
        validator.AssertValid(elements, isValid);
    }

    [Fact]
    public void should_report_correct_total_duplicates_count()
    {
        // A duplicate appearing before later-distinct items previously miscounted (Any() short-circuit):
        // distinct = {a,b,c}, so excess items = 1.
        var result = _Default.TestValidate(new Box<IEnumerable<string>?>(["a", "a", "b", "c"]));

        result.ShouldHaveValidationErrorFor(x => x.Value);
        var failure = result.Errors.Single(e =>
            string.Equals(e.PropertyName, nameof(Box<IEnumerable<string>?>.Value), StringComparison.Ordinal)
        );
        failure.FormattedMessagePlaceholderValues["TotalDuplicates"].Should().Be(1);
    }
}
