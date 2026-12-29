// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Sql;
using Headless.UnitOfWork.Internal;
using Microsoft.EntityFrameworkCore;

namespace Headless.Jobs.Infrastructure;

/// <summary>
/// Reads the store's <b>current statement</b> clock on a supplied context's own connection and transaction.
/// </summary>
/// <remarks>
/// Everywhere else in this store the database clock reaches the caller as an EF-translated <c>DateTime.UtcNow</c> in a
/// projection, which is correct because those reads run in autocommit. That does not hold for a write that joins a
/// caller's already-open transaction: PostgreSQL translates <c>DateTime.UtcNow</c> to <c>now()</c>, which is frozen at
/// TRANSACTION START, so an ambient transaction that opened minutes earlier would hand back an instant from before the
/// row existed. <c>clock_timestamp()</c> and <c>SYSUTCDATETIME()</c> are the per-statement counterparts and are
/// unaffected by the transaction's age.
/// <para>
/// Detection is by EF provider name rather than by which Headless backend package is installed, because the generic EF
/// store (no backend package, CAS claiming) still runs against these same two databases and needs the same anchor.
/// </para>
/// </remarks>
internal static class JobsStoreClock
{
    private const string _NpgsqlProvider = "Npgsql.EntityFrameworkCore.PostgreSQL";
    private const string _SqlServerProvider = "Microsoft.EntityFrameworkCore.SqlServer";

    // EF materializes a scalar SqlQueryRaw result from a column literally named "Value".
    private const string _NpgsqlStatementClockSql = """SELECT clock_timestamp() AS "Value" """;
    private const string _SqlServerStatementClockSql = "SELECT TODATETIMEOFFSET(SYSUTCDATETIME(), 0) AS [Value]";

    /// <summary>
    /// The instant a projected <c>DateTime.UtcNow</c> names. The database evaluates it in UTC, but SQL Server and
    /// SQLite return it with <see cref="DateTimeKind.Unspecified"/>, which .NET would otherwise read in the host's zone.
    /// </summary>
    public static DateTimeOffset AsInstant(DateTime storeUtcNow)
    {
        return new DateTimeOffset(DateTime.SpecifyKind(storeUtcNow, DateTimeKind.Utc), TimeSpan.Zero);
    }

    /// <summary>
    /// Reads the store's instant as of THIS statement, on <paramref name="dbContext"/>'s connection and inside
    /// whatever transaction it is enlisted in.
    /// </summary>
    /// <exception cref="NotSupportedException">
    /// The backend has no known statement-clock function. There is no portable substitute: inside a foreign
    /// transaction every EF-translated clock is a transaction-start clock on at least one supported database, and
    /// seeding a schedule position from a transaction-start clock manufactures a false backlog for the definition's
    /// missed-run policy to resolve. Failing here is deliberate — the caller can still insert positioned rows through
    /// the unseeded overload.
    /// </exception>
    public static async Task<DateTimeOffset> GetStatementUtcNowAsync(
        DbContext dbContext,
        CancellationToken cancellationToken
    )
    {
        var providerName = dbContext.Database.ProviderName;

        if (_StatementClockSql(providerName) is not { } sql)
        {
            throw new NotSupportedException(
                "Seeding a cron definition's schedule position needs the store's current-statement clock, and EF "
                    + $"provider '{providerName}' has none registered. Supported backends: "
                    + $"'{_NpgsqlProvider}' (clock_timestamp()) and '{_SqlServerProvider}' (SYSUTCDATETIME())."
            );
        }

        return await _ReadAsync(dbContext, sql, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Reads the store's instant as of THIS statement like <see cref="GetStatementUtcNowAsync"/>, or returns
    /// <see langword="null"/> without a round trip when the backend has no known statement-clock function.
    /// </summary>
    /// <remarks>
    /// For a time job's due time the caller can fall back to the host clock: generic EF promises time jobs on any
    /// backend, and on an embedded database such as SQLite the host clock IS the store clock. A cron position cannot
    /// fall back, which is why <see cref="GetStatementUtcNowAsync"/> throws instead.
    /// </remarks>
    public static async Task<DateTimeOffset?> TryGetStatementUtcNowAsync(
        DbContext dbContext,
        CancellationToken cancellationToken
    )
    {
        return _StatementClockSql(dbContext.Database.ProviderName) is { } sql
            ? await _ReadAsync(dbContext, sql, cancellationToken).ConfigureAwait(false)
            : null;
    }

    /// <summary>
    /// Whether the backend translates <c>DateTimeOffset.UtcNow</c> in a query to its own clock, so an autocommit
    /// statement can compare against it without reading the clock first. An embedded store such as SQLite runs on the
    /// host clock.
    /// </summary>
    /// <remarks>
    /// Never write <c>DateTime.UtcNow</c> in such a query: SQL Server translates it to <c>GETUTCDATE()</c>, which rounds
    /// to 3.33 ms, so it can disagree with the full-precision instants the store wrote.
    /// </remarks>
    public static bool IsTranslated(DbContext dbContext)
    {
        return _StatementClockSql(dbContext.Database.ProviderName) is not null;
    }

    private static string? _StatementClockSql(string? providerName)
    {
        return providerName switch
        {
            _NpgsqlProvider => _NpgsqlStatementClockSql,
            _SqlServerProvider => _SqlServerStatementClockSql,
            _ => null,
        };
    }

    private static Task<DateTimeOffset> _ReadAsync(DbContext dbContext, string sql, CancellationToken cancellationToken)
    {
        return SqlCancellation.ObserveAsync(
            dbContext.RunStatementAsync(
                ct => dbContext.Database.SqlQueryRaw<DateTimeOffset>(sql).SingleAsync(ct),
                cancellationToken
            ),
            cancellationToken
        );
    }
}
