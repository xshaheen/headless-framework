// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;

namespace Tests;

public sealed class CollectionValidatorsMaximumElementsTests
{
    private readonly Faker _faker = new();

    [Fact]
    public void should_not_have_error_when_elements_is_null()
    {
        var sut = ValidatorAssert.Rule<IEnumerable<int>?>(r => r.MaximumElements(_faker.Random.Int(1, 1000)));
        sut.AssertValid(null, isValid: true);
    }

    [Fact]
    public void should_not_have_error_when_elements_count_is_less_than_or_equal_to_max()
    {
        var max = _faker.Random.Int(1, 1000);
        var sut = ValidatorAssert.Rule<IEnumerable<int>?>(r => r.MaximumElements(max));
        sut.AssertValid(Enumerable.Range(1, max), isValid: true);
    }

    [Fact]
    public void should_have_error_when_elements_count_is_greater_than_max()
    {
        var max = _faker.Random.Int(1, 1000);
        var extra = _faker.Random.Int(1, 1000);
        var sut = ValidatorAssert.Rule<IEnumerable<int>?>(r => r.MaximumElements(max));
        sut.AssertValid(Enumerable.Range(1, max + extra), isValid: false, "g:maximum_elements");
    }
}
