// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.Extensions.Http.Resilience;
using Polly;

namespace Headless.Cloudflare;

/// <summary>Tunes the standard resilience pipeline of the cache purge clients.</summary>
internal static class CloudflareCachePurgeResilience
{
    /// <summary>
    /// The longest <c>Retry-After</c> the pipeline waits out on its own. A longer one comes from Cloudflare's rate
    /// limiter, whose window is minutes: waiting would hold the caller past any sensible timeout, so the response goes
    /// back to the caller as a <see cref="CloudflareApiException"/> carrying the wait.
    /// </summary>
    internal static readonly TimeSpan MaxRetryAfter = TimeSpan.FromSeconds(5);

    // Worst case under the defaults: 4 attempts of 10 seconds and 3 waits of at most MaxRetryAfter is 55 seconds, so
    // the total timeout never cuts off the last attempt.
    private static readonly TimeSpan _TotalRequestTimeout = TimeSpan.FromSeconds(60);

    internal static void Configure(HttpStandardResilienceOptions options)
    {
        options.Retry.MaxDelay = MaxRetryAfter;
        options.Retry.ShouldHandle = static args =>
            ValueTask.FromResult(
                (args.Outcome.Result is not { } response || !ExceedsMaxRetryAfter(response))
                    && HttpClientResiliencePredicates.IsTransient(args.Outcome)
            );
        options.TotalRequestTimeout.Timeout = _TotalRequestTimeout;
    }

    /// <summary>Returns whether <paramref name="response"/> asks for a wait longer than <see cref="MaxRetryAfter"/>.</summary>
    internal static bool ExceedsMaxRetryAfter(HttpResponseMessage response)
    {
        var header = response.Headers.RetryAfter;

        if (header?.Delta is { } delta)
        {
            return delta > MaxRetryAfter;
        }

        if (header?.Date is { } date)
        {
            // Measured against the response's own Date header, so a skewed local clock cannot shorten the wait. A date
            // without one is an unknown wait, which is not retried.
            return response.Headers.Date is not { } sentAt || date - sentAt > MaxRetryAfter;
        }

        return false;
    }
}
