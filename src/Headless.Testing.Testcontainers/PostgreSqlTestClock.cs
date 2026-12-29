// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text;
using Headless.Checks;
using Microsoft.Extensions.Time.Testing;
using Npgsql;

namespace Headless.Testing.Testcontainers;

/// <summary>
/// A fake application clock paired with the database clock of one PostgreSQL test database. Use
/// <see cref="ConnectionString"/> for the stores under test and register the same fake clock in the host.
/// </summary>
/// <remarks>
/// Only connections using this search path resolve unqualified <c>now()</c>, <c>clock_timestamp()</c>, and
/// <c>statement_timestamp()</c> to the test clock. Use a dedicated test database. The clock schema is first on the
/// path, so qualify application tables. PostgreSQL's own timeouts, <c>CURRENT_TIMESTAMP</c> and catalog-qualified
/// calls still use real time. Move both clocks through <see cref="AdvanceAsync"/> only.
/// </remarks>
public sealed class PostgreSqlTestClock
{
    // A sequence survives table resets and exposes the latest value even to an already-open transaction.
    // Split whole seconds from the remainder so conversion to double never rounds away a microsecond.
    private const string _Install = """
        CREATE SCHEMA headless_test_clock;
        CREATE SEQUENCE headless_test_clock.instant MINVALUE 0;
        CREATE FUNCTION headless_test_clock.clock_timestamp() RETURNS timestamptz
        LANGUAGE sql VOLATILE AS $clock$
            SELECT pg_catalog.to_timestamp(last_value / 1000000 - 62135596800)
                 + (last_value % 1000000) * interval '1 microsecond'
            FROM headless_test_clock.instant
        $clock$;
        CREATE FUNCTION headless_test_clock.now() RETURNS timestamptz
        LANGUAGE sql STABLE AS $clock$ SELECT headless_test_clock.clock_timestamp() $clock$;
        CREATE FUNCTION headless_test_clock.statement_timestamp() RETURNS timestamptz
        LANGUAGE sql STABLE AS $clock$ SELECT headless_test_clock.clock_timestamp() $clock$;
        """;

    private const string _Set = "SELECT pg_catalog.setval('headless_test_clock.instant', @instant);";
    private const string _Schema = "headless_test_clock";
    private const string _Catalog = "pg_catalog";

    // NAMEDATALEN - 1: PostgreSQL truncates a longer identifier, so the grant would reach a different role.
    private const int _MaxIdentifierBytes = 63;
    private readonly FakeTimeProvider _clock;
    private int _advancing;

    private PostgreSqlTestClock(string connectionString, FakeTimeProvider clock)
    {
        _clock = clock;
        ConnectionString = WithSearchPath(connectionString);
    }

    /// <summary>
    /// The connection string the clock was installed with, with the test clock on its search path. It keeps that
    /// login's credentials, which can move the clock.
    /// </summary>
    public string ConnectionString { get; }

    /// <summary>
    /// Returns <paramref name="connectionString"/> with <c>headless_test_clock</c> and <c>pg_catalog</c> first on its
    /// search path, so its unqualified time functions read the test clock. Use it for a login other than the one
    /// that installed the clock.
    /// </summary>
    /// <param name="connectionString">
    /// A connection string to a database with the clock installed. Its <c>Search Path</c> entries are kept after the
    /// clock's two; without any, <c>"public"</c> follows.
    /// </param>
    /// <exception cref="ArgumentException">The connection string is blank or malformed.</exception>
    /// <exception cref="ArgumentNullException">The connection string is null.</exception>
    public static string WithSearchPath(string connectionString)
    {
        Argument.IsNotNullOrWhiteSpace(connectionString);

        var builder = new NpgsqlConnectionStringBuilder(connectionString);
        var callerPath = string.IsNullOrWhiteSpace(builder.SearchPath) ? "public" : builder.SearchPath;
        var kept = _SplitSearchPath(callerPath).Where(entry => !_Names(entry, _Schema) && !_Names(entry, _Catalog));
        builder.SearchPath = string.Join(',', [_Schema, _Catalog, .. kept]);

        return builder.ConnectionString;
    }

    /// <summary>Installs one clock in the fixture's database. Disposing the fixture removes it with the database.</summary>
    /// <exception cref="ArgumentNullException">The fixture or clock is null.</exception>
    /// <exception cref="ArgumentException">The clock advances automatically on reads.</exception>
    /// <exception cref="PostgresException">The clock schema already exists or PostgreSQL refuses its creation.</exception>
    public static Task<PostgreSqlTestClock> CreateAsync(
        HeadlessPostgreSqlFixture fixture,
        FakeTimeProvider timeProvider,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(fixture);

        return CreateAsync(fixture.ConnectionString, timeProvider, cancellationToken: cancellationToken);
    }

    /// <summary>
    /// Installs one clock in the database <paramref name="ownerConnectionString"/> names, and optionally lets a
    /// restricted role read it. The clock goes away with its database.
    /// </summary>
    /// <param name="ownerConnectionString">
    /// A login that can create a schema in the target database. It owns the clock and is the one that advances it.
    /// </param>
    /// <param name="timeProvider">The application's fake clock. It must not advance on reads.</param>
    /// <param name="readerRole">
    /// An existing role, spelled exactly as PostgreSQL stores it, that may read the clock but not move it; or
    /// <see langword="null"/> to grant nothing.
    /// </param>
    /// <param name="cancellationToken">Cancels the installation.</param>
    /// <exception cref="ArgumentNullException">The connection string or clock is null.</exception>
    /// <exception cref="ArgumentException">
    /// The connection string is blank; the clock advances automatically on reads; or <paramref name="readerRole"/> is
    /// blank, holds a NUL character, is <c>"public"</c>, or is longer than 63 UTF-8 bytes.
    /// </exception>
    /// <exception cref="PostgresException">
    /// The clock schema already exists, the role does not exist, or PostgreSQL refuses the installation. Nothing is
    /// installed.
    /// </exception>
    public static async Task<PostgreSqlTestClock> CreateAsync(
        string ownerConnectionString,
        FakeTimeProvider timeProvider,
        string? readerRole = null,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNullOrWhiteSpace(ownerConnectionString);
        Argument.IsNotNull(timeProvider);
        Argument.IsEqualTo(
            timeProvider.AutoAdvanceAmount,
            TimeSpan.Zero,
            "The database clock only advances explicitly."
        );
        var grants = readerRole is null ? "" : _ReaderGrants(readerRole);
        var clock = new PostgreSqlTestClock(ownerConnectionString, timeProvider);
        await clock
            ._WriteAsync(timeProvider.GetUtcNow(), _Install + grants + _Set, cancellationToken)
            .ConfigureAwait(false);

        return clock;
    }

    /// <summary>Moves PostgreSQL first so a timer that fires during the advance sees the new instant.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The interval is negative or moves the clock out of range.</exception>
    /// <exception cref="InvalidOperationException">Another advance is in progress.</exception>
    public async Task AdvanceAsync(TimeSpan delta, CancellationToken cancellationToken = default)
    {
        Argument.IsPositiveOrZero(delta);
        if (Interlocked.Exchange(ref _advancing, 1) != 0)
        {
            throw new InvalidOperationException("A PostgreSQL test clock advance is already in progress.");
        }

        try
        {
            var next = _clock.GetUtcNow() + delta;
            await _WriteAsync(next, _Set, cancellationToken).ConfigureAwait(false);
            _clock.SetUtcNow(next);
        }
        finally
        {
            Volatile.Write(ref _advancing, 0);
        }
    }

    private async Task _WriteAsync(DateTimeOffset instant, string sql, CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
#pragma warning disable CA2100 // Constant SQL; the one caller-supplied identifier is validated and double-quoted.
        await using var command = new NpgsqlCommand(sql, connection);
#pragma warning restore CA2100
        command.Parameters.Add(new NpgsqlParameter<long>("instant", instant.UtcTicks / TimeSpan.TicksPerMicrosecond));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static string _ReaderGrants(string readerRole)
    {
        Argument.IsNotNullOrWhiteSpace(readerRole);

        // PostgreSQL reads even a quoted "public" as PUBLIC, which would grant every role.
        Argument.IsFalse(
            readerRole.Contains('\0', StringComparison.Ordinal)
                || string.Equals(readerRole, "public", StringComparison.Ordinal)
                || Encoding.UTF8.GetByteCount(readerRole) > _MaxIdentifierBytes,
            "The reader role must name one role: no NUL character, not \"public\", at most 63 UTF-8 bytes.",
            nameof(readerRole)
        );

        var role = $"\"{TestDatabaseOwner.EscapePostgreSqlIdentifier(readerRole)}\"";

        return $"""
            GRANT USAGE ON SCHEMA headless_test_clock TO {role};
            GRANT SELECT ON SEQUENCE headless_test_clock.instant TO {role};
            GRANT EXECUTE ON FUNCTION headless_test_clock.clock_timestamp(), headless_test_clock.now(),
                headless_test_clock.statement_timestamp() TO {role};

            """;
    }

    // A quoted schema name may hold a comma, so split only outside quotes.
    private static List<string> _SplitSearchPath(string searchPath)
    {
        var entries = new List<string>();
        var quoted = false;
        var start = 0;

        for (var i = 0; i <= searchPath.Length; i++)
        {
            if (i < searchPath.Length && searchPath[i] == '"')
            {
                quoted = !quoted;
            }
            else if (i == searchPath.Length || (searchPath[i] == ',' && !quoted))
            {
                var entry = searchPath[start..i].Trim();
                start = i + 1;

                if (entry.Length > 0)
                {
                    entries.Add(entry);
                }
            }
        }

        return entries;
    }

    // PostgreSQL folds an unquoted name to lower case and takes a quoted one as written.
    private static bool _Names(string entry, string schema)
    {
        // Strip exactly one pair: """pg_catalog""" names a schema whose own name holds quotes.
        return entry[0] == '"'
            ? string.Equals(entry, $"\"{schema}\"", StringComparison.Ordinal)
            : string.Equals(entry, schema, StringComparison.OrdinalIgnoreCase);
    }
}
