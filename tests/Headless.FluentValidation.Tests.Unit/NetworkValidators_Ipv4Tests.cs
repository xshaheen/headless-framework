// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;

namespace Tests;

public sealed class NetworkValidatorsIpv4Tests
{
    private static readonly InlineValidator<Box<string?>> _Validator = ValidatorAssert.Rule<string?>(r => r.Ipv4());

    [Theory]
    [InlineData(null, true)]
    [InlineData("192.168.0.1", true)]
    [InlineData("0.0.0.0", true)]
    [InlineData("255.255.255.255", true)]
    [InlineData("8.8.8.8", true)]
    [InlineData("256.0.0.1", false)]
    [InlineData("1.2.3", false)]
    [InlineData("1", false)]
    [InlineData("::1", false)]
    [InlineData("1.2.3.4.5", false)]
    [InlineData("abc", false)]
    [InlineData("010.0.0.1", false)]
    [InlineData("0x7f.0.0.1", false)]
    [InlineData("00.0.0.1", false)]
    [InlineData(" 192.168.0.1", false)]
    [InlineData("", false)]
    [InlineData(" ", false)]
    public void should_validate_ipv4(string? value, bool isValid)
    {
        _Validator.AssertValid(value, isValid, "g:invalid_ipv4");
    }
}
