// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.RegularExpressions;

namespace Headless.AuditLog;

/// <summary>The shape every audit-log storage validator requires of a configured column type.</summary>
internal static partial class AuditLogColumnType
{
    /// <summary>
    /// A plain type name with an optional precision. The column type is spliced into DDL, so nothing else is accepted.
    /// </summary>
    [GeneratedRegex(
        @"^[A-Za-z][A-Za-z0-9 ]*(\([0-9]+\))?\z",
        RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture,
        matchTimeoutMilliseconds: Timeout.Infinite
    )]
    public static partial Regex Pattern { get; }
}
