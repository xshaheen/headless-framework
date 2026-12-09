// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using Microsoft.Extensions.Logging;

namespace Headless.Cloudflare;

// Response bodies and tokens never reach a log: a purge body echoes the purged URLs, and the token is a credential.
internal static partial class CloudflareLoggerExtensions
{
    [LoggerMessage(
        EventId = 1,
        EventName = "CloudflareIpRangesRefreshed",
        Level = LogLevel.Information,
        Message = "[Cloudflare] IP ranges refreshed: {IPv4Count} IPv4 and {IPv6Count} IPv6 networks"
    )]
    internal static partial void LogIpRangesRefreshed(this ILogger logger, int ipv4Count, int ipv6Count);

    [LoggerMessage(
        EventId = 2,
        EventName = "CloudflareIpRangesRejected",
        Level = LogLevel.Warning,
        Message = "[Cloudflare] IP range refresh rejected ({Reason}); keeping the current ranges and retrying in {RetryDelay}"
    )]
    internal static partial void LogIpRangesRejected(this ILogger logger, string reason, TimeSpan retryDelay);

    [LoggerMessage(
        EventId = 3,
        EventName = "CloudflareIpRangesRefreshFailed",
        Level = LogLevel.Warning,
        Message = "[Cloudflare] IP range refresh failed; keeping the current ranges and retrying in {RetryDelay}"
    )]
    internal static partial void LogIpRangesRefreshFailed(
        this ILogger logger,
        Exception exception,
        TimeSpan retryDelay
    );

    [LoggerMessage(
        EventId = 4,
        EventName = "CloudflareCachePurgeFailed",
        Level = LogLevel.Warning,
        Message = "[Cloudflare] cache purge request {Batch} of {TotalBatches} failed with status {StatusCode}, error codes {ErrorCodes}, CF-Ray {CfRay}"
    )]
    internal static partial void LogCachePurgeFailed(
        this ILogger logger,
        int batch,
        int totalBatches,
        HttpStatusCode statusCode,
        string errorCodes,
        string? cfRay
    );
}
