// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Headless.MultiTenancy;

/// <summary>
/// Matches a normalized identifier against <see cref="TenantCatalogOptions.IdentifierPattern"/>, turning a match
/// timeout into a non-match. A singleton, so the timeout warning is once per host although
/// <see cref="TenantCatalogService"/> is scoped.
/// </summary>
internal sealed partial class TenantCatalogIdentifierPattern(
    IOptions<TenantCatalogOptions> options,
    ILogger<TenantCatalogIdentifierPattern> logger
)
{
    // 0 = not yet warned, 1 = warned. Any caller can repeat a timing-out identifier, so an unguarded warning
    // would let it flood the log.
    private int _timeoutWarningEmitted;

    public bool IsMatch(string identifier)
    {
        var pattern = options.Value.IdentifierPattern;

        try
        {
            return pattern.IsMatch(identifier);
        }
        catch (RegexMatchTimeoutException)
        {
            // The exception is not logged: its Input property holds the identifier.
            if (Interlocked.CompareExchange(ref _timeoutWarningEmitted, 1, 0) == 0)
            {
                LogPatternTimeoutWarning(logger, pattern.ToString());
            }

            return false;
        }
    }

    [LoggerMessage(
        EventId = 12,
        EventName = "HEADLESS_TENANT_IDENTIFIER_PATTERN_TIMEOUT",
        Level = LogLevel.Warning,
        Message = "TenantCatalogOptions.IdentifierPattern exceeded its match timeout and the identifier was "
            + "rejected as invalid. Pattern: '{Pattern}'. "
            + "This warning is emitted once per host and never logs the identifier."
    )]
    private static partial void LogPatternTimeoutWarning(ILogger logger, string pattern);
}
