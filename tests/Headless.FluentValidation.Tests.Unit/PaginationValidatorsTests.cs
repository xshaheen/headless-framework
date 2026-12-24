// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;

namespace Tests;

public sealed class PaginationValidatorsTests
{
    private static readonly InlineValidator<Box<int?>> _NullablePageIndex = ValidatorAssert.Rule<int?>(r =>
        r.PageIndex()
    );

    private static readonly InlineValidator<Box<int>> _PageIndex = ValidatorAssert.Rule<int>(r => r.PageIndex());
    private static readonly InlineValidator<Box<int>> _PageSize = ValidatorAssert.Rule<int>(r => r.PageSize());

    private static readonly InlineValidator<Box<string?>> _SearchQuery = ValidatorAssert.Rule<string?>(r =>
        r.SearchQuery()
    );

    [Theory]
    [InlineData(null, true)]
    [InlineData(0, true)]
    [InlineData(5, true)]
    [InlineData(-1, false)]
    public void should_validate_nullable_page_index(int? pageIndex, bool isValid)
    {
        _NullablePageIndex.AssertValid(pageIndex, isValid);
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(10, true)]
    [InlineData(-1, false)]
    public void should_validate_page_index(int pageIndex, bool isValid)
    {
        _PageIndex.AssertValid(pageIndex, isValid);
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(50, true)]
    [InlineData(100, true)]
    [InlineData(0, false)]
    [InlineData(101, false)]
    public void should_validate_page_size(int pageSize, bool isValid)
    {
        _PageSize.AssertValid(pageSize, isValid);
    }

    [Fact]
    public void should_use_custom_max_size()
    {
        var sut = ValidatorAssert.Rule<int>(r => r.PageSize(50));

        sut.AssertValid(50, isValid: true);
        sut.AssertValid(51, isValid: false);
    }

    [Fact]
    public void should_validate_search_query()
    {
        _SearchQuery.AssertValid(null, isValid: true);
        _SearchQuery.AssertValid(new string('a', 100), isValid: true);
        _SearchQuery.AssertValid(new string('a', 101), isValid: false);
    }

    [Fact]
    public void should_use_custom_max_length()
    {
        var sut = ValidatorAssert.Rule<string?>(r => r.SearchQuery(50));

        sut.AssertValid(new string('a', 50), isValid: true);
        sut.AssertValid(new string('a', 51), isValid: false);
    }
}
