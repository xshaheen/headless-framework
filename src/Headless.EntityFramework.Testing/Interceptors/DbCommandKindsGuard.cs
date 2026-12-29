// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Runtime.CompilerServices;

namespace Headless.EntityFramework.Testing;

/// <summary>Argument checks for <see cref="DbCommandKinds"/>, whose combined flags are not defined enum values.</summary>
internal static class DbCommandKindsGuard
{
    /// <summary>Refuses flags that <see cref="DbCommandKinds.All"/> does not contain.</summary>
    public static DbCommandKinds EnsureKnown(
        DbCommandKinds kinds,
        [CallerArgumentExpression(nameof(kinds))] string? paramName = null
    )
    {
        return (kinds & ~DbCommandKinds.All) == DbCommandKinds.None
            ? kinds
            : throw new ArgumentOutOfRangeException(paramName, kinds, "The command kinds contain an unknown flag.");
    }

    /// <summary>
    /// Refuses unknown flags and <see cref="DbCommandKinds.None"/>, with which an interceptor would never act and a test
    /// would pass without testing anything.
    /// </summary>
    public static DbCommandKinds EnsureAny(
        DbCommandKinds kinds,
        [CallerArgumentExpression(nameof(kinds))] string? paramName = null
    )
    {
        return EnsureKnown(kinds, paramName) != DbCommandKinds.None
            ? kinds
            : throw new ArgumentOutOfRangeException(paramName, kinds, "At least one command kind is required.");
    }
}
