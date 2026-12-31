// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Tabular.Xlsx;

/// <summary>Counts the memory one open workbook keeps against <see cref="TabularLimitsOptions.MaxRetainedBytes" />.</summary>
internal sealed class XlsxMemoryBudget
{
    // What a string object and the reference to it take besides the characters, on a 64-bit process.
    private const int _StringOverhead = 32;

    private long _used;

    /// <summary>Gets or sets the maximum. It can change, because each worksheet opens with its own limits.</summary>
    public long? Limit { get; set; }

    public static long SizeOf(int stringLength) => ((long)stringLength * sizeof(char)) + _StringOverhead;

    /// <summary>Counts bytes that stay for as long as the workbook is open.</summary>
    public void Charge(long bytes)
    {
        EnsureAvailable(bytes);
        _used += bytes;
    }

    public void Release(long bytes) => _used -= bytes;

    /// <summary>Fails when <paramref name="bytes" /> more would pass the maximum, without counting them.</summary>
    public void EnsureAvailable(long bytes)
    {
        if (Limit is { } limit && bytes > limit - _used)
        {
            throw new TabularException(TabularErrors.TabularRetainedMemoryLimitExceeded(limit));
        }
    }
}
