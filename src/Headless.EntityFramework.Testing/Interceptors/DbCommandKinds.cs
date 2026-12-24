// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.EntityFramework.Testing;

/// <summary>Which EF Core command execution entry points a test interceptor observes.</summary>
[PublicAPI]
[Flags]
public enum DbCommandKinds
{
    /// <summary>Observe no commands.</summary>
    None = 0,

    /// <summary>Observe data-reader commands (<c>ExecuteReader</c> / <c>ExecuteReaderAsync</c>).</summary>
    Reader = 1 << 0,

    /// <summary>Observe non-query commands (<c>ExecuteNonQuery</c> / <c>ExecuteNonQueryAsync</c>).</summary>
    NonQuery = 1 << 1,

    /// <summary>Observe scalar commands (<c>ExecuteScalar</c> / <c>ExecuteScalarAsync</c>).</summary>
    Scalar = 1 << 2,

    /// <summary>Observe both reader and scalar commands.</summary>
    Reads = Reader | Scalar,

    /// <summary>Observe reader, non-query, and scalar commands.</summary>
    All = Reader | NonQuery | Scalar,
}
