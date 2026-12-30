// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Frozen;
using Headless.Fencing;

namespace Headless.Jobs.Internal;

/// <summary>The declared widths of the job store's text columns.</summary>
internal static class JobsColumnLengths
{
    public const int Enum = 32;
    public const int Name = JobContract.NameMaxLength;
    public const int Version = JobContract.VersionMaxLength;
    public const int OwnerId = FencingFieldLimits.HolderMaxLength;
}

/// <summary>Enums are stored as their member names.</summary>
internal static class JobsEnumText<TEnum>
    where TEnum : struct, Enum
{
    private static readonly FrozenDictionary<TEnum, string> _Names = System
        .Enum.GetValues<TEnum>()
        .Distinct()
        .ToFrozenDictionary(static value => value, static value => value.ToString());

    public static string Of(TEnum value)
    {
        return _Names.TryGetValue(value, out var name)
            ? name
            : throw new ArgumentOutOfRangeException(nameof(value), value, $"Unknown {typeof(TEnum).Name} value.");
    }

    /// <summary>The member's name as a quoted SQL literal, for predicates the planner must see the value of.</summary>
    public static string Literal(TEnum value)
    {
        return "'" + Of(value) + "'";
    }
}
