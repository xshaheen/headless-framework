// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Authentication;
using Headless.Hosting.Schema;
using Headless.Sql.SqlServer;
using Headless.Testing.Testcontainers;
using Headless.UnitOfWork;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Tests;

[UsedImplicitly]
[CollectionDefinition(DisableParallelization = true)]
public sealed class SqlServerAuthenticationFixture
    : HeadlessSqlServerFixture,
        ICollectionFixture<SqlServerAuthenticationFixture>,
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
        await using var connection = new SqlConnection(ConnectionString);
        await factory.RunAsync(connection, (unit, _) => operation(unit), cancellationToken);
    }

    public Task<TestUnit> BeginUnitAsync(IUnitOfWorkFactory factory, CancellationToken cancellationToken) =>
        _BeginUnitAsync(factory, ConnectionString, cancellationToken);

    public Task<TestUnit> BeginIncompatibleUnitAsync(IUnitOfWorkFactory factory, CancellationToken cancellationToken) =>
        _BeginUnitAsync(factory, OtherDatabaseConnectionString, cancellationToken);

    public async Task<TestUnit> EnlistObservedUnitAsync(IUnitOfWorkFactory factory, CancellationToken cancellationToken)
    {
        var connection = new SqlConnection(ConnectionString);
        await connection.OpenAsync(cancellationToken);
        var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken);

        return new TestUnit(factory.Enlist(connection, transaction), connection, transaction);
    }

    private static async Task<TestUnit> _BeginUnitAsync(
        IUnitOfWorkFactory factory,
        string connectionString,
        CancellationToken cancellationToken
    )
    {
        var connection = new SqlConnection(connectionString);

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
        var connectionString = new SqlConnectionStringBuilder(ConnectionString) { MaxPoolSize = 30 }.ToString();

        setup.UseSqlServer(options =>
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

        var dialect = SqlServerDialect.Instance;
        var challenges = dialect.Qualify("headless", challengesTable);
        var sessions = dialect.Qualify("headless", sessionsTable);
        var authenticators = dialect.Qualify("headless", authenticatorsTable);
        var recoveryCodes = dialect.Qualify("headless", recoveryCodesTable);
        var shiftExpr = static (string col) => SqlServerDialect.Instance.ShiftByDuration(col, "Shift", subtract: true);

        await using var conn = new SqlConnection(ConnectionString);
        await conn.OpenAsync(cancellationToken);

        var shiftChallenges =
            $"UPDATE {challenges} SET CreatedAt = {shiftExpr("CreatedAt")}, ExpiresAt = {shiftExpr("ExpiresAt")}, "
            + $"ConsumedAt = CASE WHEN ConsumedAt IS NOT NULL THEN {shiftExpr("ConsumedAt")} ELSE NULL END, "
            + $"RevokedAt = CASE WHEN RevokedAt IS NOT NULL THEN {shiftExpr("RevokedAt")} ELSE NULL END;";
        await using (var cmd = new SqlCommand(shiftChallenges, conn))
        {
            dialect.AddDuration(cmd, "Shift", by);
            await cmd.ExecuteNonQueryAsync(cancellationToken);
        }

        var shiftSessions =
            $"UPDATE {sessions} SET CreatedAt = {shiftExpr("CreatedAt")}, "
            + $"RotatedAt = CASE WHEN RotatedAt IS NOT NULL THEN {shiftExpr("RotatedAt")} ELSE NULL END, "
            + $"IdleExpiresAt = {shiftExpr("IdleExpiresAt")}, "
            + $"AbsoluteExpiresAt = {shiftExpr("AbsoluteExpiresAt")}, "
            + $"RevokedAt = CASE WHEN RevokedAt IS NOT NULL THEN {shiftExpr("RevokedAt")} ELSE NULL END;";
        await using (var cmd = new SqlCommand(shiftSessions, conn))
        {
            dialect.AddDuration(cmd, "Shift", by);
            await cmd.ExecuteNonQueryAsync(cancellationToken);
        }

        var shiftAuthenticators =
            $"UPDATE {authenticators} SET SetupAt = {shiftExpr("SetupAt")}, "
            + $"ConfirmedAt = CASE WHEN ConfirmedAt IS NOT NULL THEN {shiftExpr("ConfirmedAt")} ELSE NULL END;";
        await using (var cmd = new SqlCommand(shiftAuthenticators, conn))
        {
            dialect.AddDuration(cmd, "Shift", by);
            await cmd.ExecuteNonQueryAsync(cancellationToken);
        }

        var shiftRecoveryCodes = $"UPDATE {recoveryCodes} SET CreatedAt = {shiftExpr("CreatedAt")};";
        await using (var cmd = new SqlCommand(shiftRecoveryCodes, conn))
        {
            dialect.AddDuration(cmd, "Shift", by);
            await cmd.ExecuteNonQueryAsync(cancellationToken);
        }
    }
}
