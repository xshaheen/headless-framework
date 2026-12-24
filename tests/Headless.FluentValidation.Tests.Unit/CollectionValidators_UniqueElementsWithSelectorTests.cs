// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;

namespace Tests;

public sealed class CollectionValidatorsUniqueElementsWithSelectorTests
{
    private sealed record TestElement(string Value);

    private static readonly InlineValidator<Box<IEnumerable<TestElement>?>> _Default =
        ValidatorAssert.Rule<IEnumerable<TestElement>?>(r => r.UniqueElements(x => x.Value));

    private static readonly InlineValidator<Box<IEnumerable<TestElement>?>> _IgnoreCase =
        ValidatorAssert.Rule<IEnumerable<TestElement>?>(r =>
            r.UniqueElements(x => x.Value, StringComparer.OrdinalIgnoreCase)
        );

    [Theory]
    [InlineData(false, null, true)]
    [InlineData(false, new[] { "a", "b", "c" }, true)]
    [InlineData(false, new[] { "a", "b", "a" }, false)]
    [InlineData(true, new[] { "a", "b", "c" }, true)]
    [InlineData(true, new[] { "a", "b", "A" }, false)]
    public void should_validate_unique_elements_with_selector(bool ignoreCase, string[]? values, bool isValid)
    {
        var validator = ignoreCase ? _IgnoreCase : _Default;
        var elements = values?.Select(v => new TestElement(v));

        validator.AssertValid(elements, isValid);
    }
}
