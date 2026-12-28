// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;

namespace Tests;

public sealed class NetworkValidatorsIpAddressTests
{
    private static readonly InlineValidator<Box<string?>> _Validator = ValidatorAssert.Rule<string?>(r =>
        r.IpAddress()
    );

    [Theory]
    [InlineData(null, true)]
    [InlineData("192.168.0.1", true)]
    [InlineData("8.8.8.8", true)]
    [InlineData("::1", true)]
    [InlineData("2001:db8::1", true)]
    [InlineData("::ffff:192.168.1.1", true)]
    [InlineData("fe80::1%eth0.100", true)]
    [InlineData("::ffff:192.168.1.1%eth0.100", true)]
    [InlineData("::ffff:010.0.0.1", false)]
    [InlineData("256.0.0.1", false)]
    [InlineData("1", false)]
    [InlineData("1.2.3", false)]
    [InlineData("abc", false)]
    [InlineData("010.0.0.1", false)]
    [InlineData("0x7f.0.0.1", false)]
    [InlineData("[::1]", false)]
    [InlineData("[::1]:8080", false)]
    [InlineData("", false)]
    [InlineData(" ", false)]
    public void should_validate_ip_address(string? value, bool isValid)
    {
        _Validator.AssertValid(value, isValid, "g:invalid_ip");
    }
}
