// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;

namespace Tests;

public sealed class NetworkValidatorsIpv6Tests
{
    private static readonly InlineValidator<Box<string?>> _Validator = ValidatorAssert.Rule<string?>(r => r.Ipv6());

    [Theory]
    [InlineData(null, true)]
    [InlineData("::1", true)]
    [InlineData("2001:db8::1", true)]
    [InlineData("fe80::1", true)]
    [InlineData("::", true)]
    [InlineData("2001:0db8:0000:0000:0000:ff00:0042:8329", true)]
    [InlineData("fe80::1%eth0.100", true)]
    [InlineData("fe80::1%eth0:1", true)]
    [InlineData("::ffff:192.168.1.1%eth0.100", true)]
    [InlineData("::ffff:010.0.0.1", false)]
    [InlineData("192.168.0.1", false)]
    [InlineData("abc", false)]
    [InlineData("12345::", false)]
    [InlineData("[::1]", false)]
    [InlineData("[::1]:8080", false)]
    [InlineData(" ::1", false)]
    [InlineData("", false)]
    [InlineData(" ", false)]
    [InlineData("1.2.3.4", false)]
    public void should_validate_ipv6(string? value, bool isValid)
    {
        _Validator.AssertValid(value, isValid, "g:invalid_ipv6");
    }
}
