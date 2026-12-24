// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Http;

namespace Tests.Constants;

public sealed class HttpHeaderNamesTests
{
    [Fact]
    public void should_have_expected_value_when_idempotency_key()
    {
        HttpHeaderNames.IdempotencyKey.Should().Be("Idempotency-Key");
    }

    [Fact]
    public void should_have_expected_value_when_idempotent_replayed()
    {
        HttpHeaderNames.IdempotentReplayed.Should().Be("Idempotent-Replayed");
    }

    [Fact]
    public void should_have_the_standard_names_of_the_precondition_and_challenge_headers()
    {
        HttpHeaderNames.IfMatch.Should().Be("If-Match");
        HttpHeaderNames.IfNoneMatch.Should().Be("If-None-Match");
        HttpHeaderNames.RetryAfter.Should().Be("Retry-After");
        HttpHeaderNames.WwwAuthenticate.Should().Be("WWW-Authenticate");
    }
}
