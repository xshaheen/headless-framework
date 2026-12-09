// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;

namespace Tests;

public sealed class CollectionValidatorsMinimumElementsTests
{
    private readonly Faker _faker = new();

    [Fact]
    public void should_not_have_error_when_elements_is_null()
    {
        var sut = ValidatorAssert.Rule<IEnumerable<int>?>(r => r.MinimumElements(_faker.Random.Int(1, 1000)));
        sut.AssertValid(null, isValid: true);
    }

    [Fact]
    public void should_not_have_error_when_elements_count_is_greater_than_or_equal_to_min()
    {
        var min = _faker.Random.Int(1, 1000);
        var sut = ValidatorAssert.Rule<IEnumerable<int>?>(r => r.MinimumElements(min));
        sut.AssertValid(Enumerable.Range(1, min), isValid: true);
    }

    [Fact]
    public void should_have_error_when_elements_count_is_less_than_min()
    {
        // At least 2, so a list one element short of min exists; Int(1, 0) throws when min draws 1.
        var min = _faker.Random.Int(2, 1000);
        var extra = _faker.Random.Int(1, min - 1);
        var sut = ValidatorAssert.Rule<IEnumerable<int>?>(r => r.MinimumElements(min));
        sut.AssertValid(Enumerable.Range(1, min - extra), isValid: false);
    }
}
