// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;

namespace Tests;

public sealed class IdValidatorsTests
{
    private static readonly InlineValidator<Box<Guid>> _Guid = ValidatorAssert.Rule<Guid>(r => r.Id());
    private static readonly InlineValidator<Box<Guid?>> _NullableGuid = ValidatorAssert.Rule<Guid?>(r => r.Id());
    private static readonly InlineValidator<Box<string?>> _String = ValidatorAssert.Rule<string?>(r => r.Id());
    private static readonly InlineValidator<Box<int>> _Int = ValidatorAssert.Rule<int>(r => r.Id());
    private static readonly InlineValidator<Box<int?>> _NullableInt = ValidatorAssert.Rule<int?>(r => r.Id());
    private static readonly InlineValidator<Box<long>> _Long = ValidatorAssert.Rule<long>(r => r.Id());
    private static readonly InlineValidator<Box<long?>> _NullableLong = ValidatorAssert.Rule<long?>(r => r.Id());

    [Fact]
    public void should_validate_guid_id()
    {
        _Guid.AssertValid(Guid.NewGuid(), isValid: true);
        _Guid.AssertValid(Guid.Empty, isValid: false);
    }

    [Fact]
    public void should_validate_nullable_guid_id()
    {
        _NullableGuid.AssertValid(null, isValid: true);
        _NullableGuid.AssertValid(Guid.NewGuid(), isValid: true);
        _NullableGuid.AssertValid(Guid.Empty, isValid: false);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("abc123", true)]
    [InlineData("", false)]
    public void should_validate_string_id(string? id, bool isValid)
    {
        _String.AssertValid(id, isValid);
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(0, false)]
    [InlineData(-1, false)]
    public void should_validate_int_id(int id, bool isValid)
    {
        _Int.AssertValid(id, isValid);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData(1, true)]
    [InlineData(0, false)]
    public void should_validate_nullable_int_id(int? id, bool isValid)
    {
        _NullableInt.AssertValid(id, isValid);
    }

    [Theory]
    [InlineData(1L, true)]
    [InlineData(0L, false)]
    [InlineData(-1L, false)]
    public void should_validate_long_id(long id, bool isValid)
    {
        _Long.AssertValid(id, isValid);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData(1L, true)]
    [InlineData(0L, false)]
    public void should_validate_nullable_long_id(long? id, bool isValid)
    {
        _NullableLong.AssertValid(id, isValid);
    }
}
