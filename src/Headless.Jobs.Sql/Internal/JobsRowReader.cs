// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using System.Runtime.InteropServices;

namespace Headless.Jobs.Internal;

/// <summary>Reads a row's columns in the order they were selected.</summary>
[StructLayout(LayoutKind.Auto)]
internal struct JobsRowReader(DbDataReader reader, int start = 0)
{
    private int _ordinal = start;

    public Guid Guid() => reader.GetGuid(_ordinal++);

    public Guid? NullableGuid() => _IsNull() ? null : reader.GetGuid(_ordinal++);

    public string String() => reader.GetString(_ordinal++);

    public string? NullableString() => _IsNull() ? null : reader.GetString(_ordinal++);

    public short Int16() => reader.GetInt16(_ordinal++);

    public int Int32() => reader.GetInt32(_ordinal++);

    public int? NullableInt32() => _IsNull() ? null : reader.GetInt32(_ordinal++);

    public long Int64() => reader.GetInt64(_ordinal++);

    public long? NullableInt64() => _IsNull() ? null : reader.GetInt64(_ordinal++);

    public double? NullableDouble() => _IsNull() ? null : reader.GetDouble(_ordinal++);

    public bool Boolean() => reader.GetBoolean(_ordinal++);

    public bool? NullableBoolean() => _IsNull() ? null : reader.GetBoolean(_ordinal++);

    public DateTimeOffset Instant() => _Unbounded(reader.GetFieldValue<DateTimeOffset>(_ordinal++));

    public DateTimeOffset? NullableInstant() =>
        _IsNull() ? null : _Unbounded(reader.GetFieldValue<DateTimeOffset>(_ordinal++));

    public byte[] Binary() => reader.GetFieldValue<byte[]>(_ordinal++);

    public byte[]? NullableBinary() => _IsNull() ? null : reader.GetFieldValue<byte[]>(_ordinal++);

    public TEnum Enum<TEnum>()
        where TEnum : struct, System.Enum => System.Enum.Parse<TEnum>(reader.GetString(_ordinal++));

    /// <summary>Reads a stored name, or <see langword="null" /> for one this build does not declare.</summary>
    public TEnum? KnownEnum<TEnum>()
        where TEnum : struct, System.Enum =>
        System.Enum.TryParse<TEnum>(reader.GetString(_ordinal++), ignoreCase: false, out var value) ? value : null;

    public TEnum? NullableEnum<TEnum>()
        where TEnum : struct, System.Enum => _IsNull() ? null : System.Enum.Parse<TEnum>(reader.GetString(_ordinal++));

    // DateTimeOffset.MaxValue marks "never". A store that keeps microseconds returns it a few ticks short, which no
    // longer compares equal to the mark.
    private static DateTimeOffset _Unbounded(DateTimeOffset value)
    {
        return value.UtcTicks >= DateTimeOffset.MaxValue.UtcTicks - TimeSpan.TicksPerMicrosecond
            ? DateTimeOffset.MaxValue
            : value;
    }

    // A null column is consumed here, so the caller's conditional reads the column exactly once either way.
    private bool _IsNull()
    {
        if (!reader.IsDBNull(_ordinal))
        {
            return false;
        }

        _ordinal++;

        return true;
    }
}
