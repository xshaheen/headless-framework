// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Authentication;
using Headless.Hosting.Schema;
using Headless.Sql.PostgreSql;
using Headless.Testing.Testcontainers;
using Headless.UnitOfWork;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Npgsql;

namespace Tests;

[UsedImplicitly]
[CollectionDefinition(DisableParallelization = true)]
public sealed class PostgreSqlAuthenticationFixture
    : HeadlessPostgreSqlFixture,
        ICollectionFixture<PostgreSqlAuthenticationFixture>,
        IAuthenticationFixture
{
    private string OtherDatabaseConnectionString => ConnectionStringFor(DerivedDatabaseName("other"));

    protected override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        await CreateDatabaseAsync(DerivedDatabaseName("other"), CancellationToken.None);
    }

    public async Task RunUnitAsync(
        IUnitOfWorkFactory factory,
        Func<IUnitOfWork, Task> operation,
        CancellationToken cancellationToken
    )
    {
        await using var connection = new NpgsqlConnection(ConnectionString);
        await factory.RunAsync(connection, (unit, _) => operation(unit), cancellationToken);
    }

    public Task<TestUnit> BeginUnitAsync(IUnitOfWorkFactory factory, CancellationToken cancellationToken) =>
        _BeginUnitAsync(factory, ConnectionString, cancellationToken);

    public Task<TestUnit> BeginIncompatibleUnitAsync(IUnitOfWorkFactory factory, CancellationToken cancellationToken) =>
        _BeginUnitAsync(factory, OtherDatabaseConnectionString, cancellationToken);

    public async Task<TestUnit> EnlistObservedUnitAsync(IUnitOfWorkFactory factory, CancellationToken cancellationToken)
    {
        var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync(cancellationToken);
        var transaction = (NpgsqlTransaction)await connection.BeginTransactionAsync(cancellationToken);

        return new TestUnit(factory.Enlist(connection, transaction), connection, transaction);
    }

    private static async Task<TestUnit> _BeginUnitAsync(
        IUnitOfWorkFactory factory,
        string connectionString,
        CancellationToken cancellationToken
    )
    {
        var connection = new NpgsqlConnection(connectionString);

        return new TestUnit(await factory.BeginAsync(connection, cancellationToken), connection);
    }

    public void ConfigureStorage(
        HeadlessAuthenticationSetupBuilder setup,
        string challengesTable,
        string sessionsTable,
        string authenticatorsTable,
        string recoveryCodesTable,
        FakeTimeProvider timeProvider
    )
    {
        var connectionString = new NpgsqlConnectionStringBuilder(ConnectionString) { MaxPoolSize = 30 }.ToString();

        setup.UsePostgreSql(options =>
        {
            options.ConnectionString = connectionString;
            options.ChallengesTableName = challengesTable;
            options.SessionsTableName = sessionsTable;
            options.AuthenticatorsTableName = authenticatorsTable;
            options.RecoveryCodesTableName = recoveryCodesTable;
        });
    }

    public async Task ProvisionSchemaAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        var runner = new SchemaRunner(services.GetServices<SchemaContribution>());
        await runner.ApplyAsync(cancellationToken);
    }

    public async Task AdvanceStoreClockAsync(
        TimeSpan by,
        string challengesTable,
        string sessionsTable,
        string authenticatorsTable,
        string recoveryCodesTable,
        FakeTimeProvider timeProvider,
        CancellationToken cancellationToken
    )
    {
        timeProvider.Advance(by);

        var dialect = PostgreSqlDialect.Instance;
        var challenges = dialect.Qualify("headless", challengesTable);
        var sessions = dialect.Qualify("headless", sessionsTable);
        var authenticators = dialect.Qualify("headless", authenticatorsTable);
        var recoveryCodes = dialect.Qualify("headless", recoveryCodesTable);

        await using var conn = new NpgsqlConnection(ConnectionString);
        await conn.OpenAsync(cancellationToken);

        var shiftChallenges =
            $"UPDATE {challenges} SET created_at = created_at - @Shift, expires_at = expires_at - @Shift, "
            + "consumed_at = CASE WHEN consumed_at IS NOT NULL THEN consumed_at - @Shift ELSE NULL END, "
            + "revoked_at = CASE WHEN revoked_at IS NOT NULL THEN revoked_at - @Shift ELSE NULL END;";
        await using (var cmd = new NpgsqlCommand(shiftChallenges, conn))
        {
            cmd.Parameters.AddWithValue("Shift", by);
            await cmd.ExecuteNonQueryAsync(cancellationToken);
        }

        var shiftSessions =
            $"UPDATE {sessions} SET created_at = created_at - @Shift, "
            + "rotated_at = CASE WHEN rotated_at IS NOT NULL THEN rotated_at - @Shift ELSE NULL END, "
            + "idle_expires_at = idle_expires_at - @Shift, "
            + "absolute_expires_at = absolute_expires_at - @Shift, "
            + "revoked_at = CASE WHEN revoked_at IS NOT NULL THEN revoked_at - @Shift ELSE NULL END;";
        await using (var cmd = new NpgsqlCommand(shiftSessions, conn))
        {
            cmd.Parameters.AddWithValue("Shift", by);
            await cmd.ExecuteNonQueryAsync(cancellationToken);
        }

        var shiftAuthenticators =
            $"UPDATE {authenticators} SET setup_at = setup_at - @Shift, "
            + "confirmed_at = CASE WHEN confirmed_at IS NOT NULL THEN confirmed_at - @Shift ELSE NULL END;";
        await using (var cmd = new NpgsqlCommand(shiftAuthenticators, conn))
        {
            cmd.Parameters.AddWithValue("Shift", by);
            await cmd.ExecuteNonQueryAsync(cancellationToken);
        }

        var shiftRecoveryCodes = $"UPDATE {recoveryCodes} SET created_at = created_at - @Shift;";
        await using (var cmd = new NpgsqlCommand(shiftRecoveryCodes, conn))
        {
            cmd.Parameters.AddWithValue("Shift", by);
            await cmd.ExecuteNonQueryAsync(cancellationToken);
        }
    }
}
