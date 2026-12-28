// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Microsoft.Extensions.Time.Testing;
using Npgsql;

namespace Headless.Testing.Testcontainers;

/// <summary>
/// A fake application clock paired with the database clock of one PostgreSQL test fixture. Use
/// <see cref="ConnectionString"/> for the stores under test and register the same fake clock in the host.
/// </summary>
/// <remarks>
/// Only connections using this search path resolve unqualified <c>now()</c>, <c>clock_timestamp()</c>, and
/// <c>statement_timestamp()</c> to the test clock. Use a dedicated fixture database. The clock schema is first on the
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
    private readonly FakeTimeProvider _clock;
    private int _advancing;

    private PostgreSqlTestClock(string connectionString, FakeTimeProvider clock)
    {
        _clock = clock;
        ConnectionString = new NpgsqlConnectionStringBuilder(connectionString)
        {
            SearchPath = "headless_test_clock,pg_catalog,public",
        }.ConnectionString;
    }

    /// <summary>The fixture's database with the test clock on its search path.</summary>
    public string ConnectionString { get; }

    /// <summary>Installs one clock in the fixture's database. Disposing the fixture removes it with the database.</summary>
    /// <exception cref="ArgumentNullException">The fixture or clock is null.</exception>
    /// <exception cref="ArgumentException">The clock advances automatically on reads.</exception>
    /// <exception cref="PostgresException">The clock schema already exists or PostgreSQL refuses its creation.</exception>
    public static async Task<PostgreSqlTestClock> CreateAsync(
        HeadlessPostgreSqlFixture fixture,
        FakeTimeProvider timeProvider,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(fixture);
        Argument.IsNotNull(timeProvider);
        Argument.IsEqualTo(
            timeProvider.AutoAdvanceAmount,
            TimeSpan.Zero,
            "The database clock only advances explicitly."
        );
        var clock = new PostgreSqlTestClock(fixture.ConnectionString, timeProvider);
        await clock._WriteAsync(timeProvider.GetUtcNow(), install: true, cancellationToken).ConfigureAwait(false);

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
            await _WriteAsync(next, install: false, cancellationToken).ConfigureAwait(false);
            _clock.SetUtcNow(next);
        }
        finally
        {
            Volatile.Write(ref _advancing, 0);
        }
    }

    private async Task _WriteAsync(DateTimeOffset instant, bool install, CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = install
            ? new NpgsqlCommand(_Install + _Set, connection)
            : new NpgsqlCommand(_Set, connection);
        command.Parameters.Add(new NpgsqlParameter<long>("instant", instant.UtcTicks / TimeSpan.TicksPerMicrosecond));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
}
