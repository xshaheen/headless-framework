// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using Microsoft.Extensions.Logging;

namespace Headless.Messaging.Internal;

internal static class CultureContextScope
{
    public static ResolvedCulture Resolve(IDictionary<string, string?> headers, ILogger? logger)
    {
        var culture = _ResolveHeader(headers, Headers.Culture, logger);
        var uiCulture = _ResolveHeader(headers, Headers.UICulture, logger);
        return new ResolvedCulture(culture, uiCulture);
    }

    public static IDisposable? ChangeFromEnvelope(IDictionary<string, string?> headers, ILogger? logger)
    {
        return Enter(Resolve(headers, logger));
    }

    public static IDisposable? Enter(ResolvedCulture resolved) =>
        CultureHelper.UseOverrides(resolved.Culture, resolved.UICulture);

    private static CultureInfo? _ResolveHeader(IDictionary<string, string?> headers, string headerName, ILogger? logger)
    {
        if (!headers.TryGetValue(headerName, out var raw) || string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        if (raw.Length > MessageOptions.CultureMaxLength || !CultureHelper.TryGetCultureInfo(raw, out var culture))
        {
            logger?.CultureHeaderRejected(headerName, LogSanitizer.Sanitize(raw, MessageOptions.CultureMaxLength));
            return null;
        }

        return culture;
    }
}
