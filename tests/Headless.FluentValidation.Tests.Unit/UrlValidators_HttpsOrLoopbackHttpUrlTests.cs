// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;

namespace Tests;

public sealed class UrlValidatorsHttpsOrLoopbackHttpUrlTests
{
    private static readonly InlineValidator<Box<string?>> _Validator = ValidatorAssert.Rule<string?>(r =>
        r.HttpsOrLoopbackHttpUrl()
    );

    [Theory]
    [InlineData(null, true)]
    [InlineData("https://example.com/api", true)]
    [InlineData("https://example.com/profiles/@alice", true)]
    [InlineData("https://10.0.0.10/api", true)]
    [InlineData("http://localhost:5000/api", true)]
    [InlineData("http://127.0.0.1:5000/api", true)]
    [InlineData("http://[::1]:5000/api", true)]
    [InlineData("http://example.com/api", false)]
    [InlineData("http://10.0.0.10/api", false)]
    [InlineData("http://internal-api/api", false)]
    [InlineData("https://user:password@example.com/api", false)]
    [InlineData("http://user:password@localhost:5000/api", false)]
    [InlineData("https://@example.com/api", false)]
    [InlineData("http://@localhost:5000/api", false)]
    [InlineData("not-a-url", false)]
    [InlineData("ftp://example.com/api", false)]
    public void should_validate_https_or_loopback_http_url(string? endpoint, bool isValid)
    {
        _Validator.AssertValid(endpoint, isValid);
    }
}
