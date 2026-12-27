// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.Extensions.Http.Resilience;

namespace Headless.Payments.Paymob.CashOut.Internal;

/// <summary>Tunes the standard resilience pipeline of the Paymob CashOut HTTP client.</summary>
internal static class PaymobCashOutResilience
{
    /// <summary>
    /// The longest <c>Retry-After</c> the pipeline waits out in-process. Paymob rate-limits budget and transaction
    /// inquiries to 5 requests per minute; waiting out a minute-scale Retry-After would stall until
    /// <c>TotalRequestTimeout</c> turns a clean 429 into Unknown.
    /// </summary>
    internal static readonly TimeSpan MaxRetryAfter = TimeSpan.FromSeconds(5);

    // Worst case under the defaults: 4 attempts of 10 seconds and 3 waits of at most MaxRetryAfter is 55 seconds,
    // so the total timeout never cuts off the last attempt.
    private static readonly TimeSpan _TotalRequestTimeout = TimeSpan.FromSeconds(60);

    internal static void Configure(HttpStandardResilienceOptions options)
    {
        var previousShouldHandle = options.Retry.ShouldHandle;

        options.Retry.MaxDelay = MaxRetryAfter;
        options.Retry.ShouldHandle = args =>
            args.Outcome.Result is { } response && ExceedsMaxRetryAfter(response)
                ? ValueTask.FromResult(false)
                : previousShouldHandle(args);
        options.TotalRequestTimeout.Timeout = _TotalRequestTimeout;
    }

    internal static bool ExceedsMaxRetryAfter(HttpResponseMessage response)
    {
        return ExceedsMaxRetryAfter(response, TimeProvider.System.GetUtcNow());
    }

    internal static bool ExceedsMaxRetryAfter(HttpResponseMessage response, DateTimeOffset now)
    {
        var header = response.Headers.RetryAfter;

        if (header?.Delta is { } delta)
        {
            return delta > MaxRetryAfter;
        }

        if (header?.Date is { } date)
        {
            // Guard against both a long server-side delay (date - sentAt) and local clock lag
            // (date - now), since Polly computes its retry sleep from the local wall clock.
            return response.Headers.Date is not { } sentAt
                || date - sentAt > MaxRetryAfter
                || date - now > MaxRetryAfter;
        }

        return false;
    }
}
