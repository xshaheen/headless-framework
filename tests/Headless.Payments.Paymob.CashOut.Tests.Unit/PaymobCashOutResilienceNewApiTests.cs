// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using System.Net.Http.Headers;
using Headless.Payments.Paymob.CashOut.Internal;
using Headless.Testing.Tests;

namespace Tests;

public sealed class PaymobCashOutResilienceNewApiTests : TestBase
{
    [Fact]
    public void should_evaluate_retry_after_cap_for_delta_http_date_missing_date_and_lagged_local_clock()
    {
        // given
        var now = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

        using var shortDelta = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        shortDelta.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(5));

        using var longDelta = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        longDelta.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(6));

        using var shortHttpDate = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        shortHttpDate.Headers.Date = now;
        shortHttpDate.Headers.RetryAfter = new RetryConditionHeaderValue(now.AddSeconds(5));

        using var longHttpDate = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        longHttpDate.Headers.Date = now;
        longHttpDate.Headers.RetryAfter = new RetryConditionHeaderValue(now.AddSeconds(6));

        using var missingDateHeader = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        missingDateHeader.Headers.RetryAfter = new RetryConditionHeaderValue(now.AddSeconds(2));

        using var laggedLocalClock = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        laggedLocalClock.Headers.Date = now.AddSeconds(30);
        laggedLocalClock.Headers.RetryAfter = new RetryConditionHeaderValue(now.AddSeconds(32));

        // then
        PaymobCashOutResilience.ExceedsMaxRetryAfter(shortDelta, now).Should().BeFalse();
        PaymobCashOutResilience.ExceedsMaxRetryAfter(longDelta, now).Should().BeTrue();
        PaymobCashOutResilience.ExceedsMaxRetryAfter(shortHttpDate, now).Should().BeFalse();
        PaymobCashOutResilience.ExceedsMaxRetryAfter(longHttpDate, now).Should().BeTrue();
        PaymobCashOutResilience.ExceedsMaxRetryAfter(missingDateHeader, now).Should().BeTrue();
        PaymobCashOutResilience.ExceedsMaxRetryAfter(laggedLocalClock, now).Should().BeTrue();
    }
}
