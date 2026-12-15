// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Sql.PostgreSql;

namespace Headless.Encryption.PostgreSql;

/// <summary>PostgreSQL expressions for text columns written by <see cref="BlindIndex.ToBase64Url" />.</summary>
[PublicAPI]
public static class PostgreSqlBlindIndex
{
    /// <summary>Builds an integer expression for the stored lookup version. A SQL null yields null.</summary>
    /// <param name="column">One unquoted column name. The expression quotes it as a single identifier.</param>
    /// <returns>A SQL expression for a valid blind index. It does not validate the hash.</returns>
    /// <exception cref="ArgumentException"><paramref name="column" /> is null, blank or contains a NUL character.</exception>
    public static string KeyVersionSql(string column)
    {
        Argument.IsNotNullOrWhiteSpace(column);
        Argument.IsFalse(
            column.Contains('\0', StringComparison.Ordinal),
            "A column name cannot contain NUL.",
            nameof(column)
        );
        var identifier = PostgreSqlDialect.Instance.Quote(column);

        // Two complete base64 groups cover the big-endian version regardless of the unpadded hash length.
        var prefix = $"decode(translate(left({identifier}, 8), '-_', '+/'), 'base64')";

        return $"('x' || encode(substring({prefix} from 1 for 4), 'hex'))::bit(32)::integer";
    }
}
