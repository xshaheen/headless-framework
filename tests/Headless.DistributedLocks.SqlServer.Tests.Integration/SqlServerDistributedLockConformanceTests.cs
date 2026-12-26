// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.DistributedLocks;
using Headless.Hosting.Schema;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>
/// Runs the cross-provider lock conformance contract (<see cref="DistributedLockTestsBase"/>)
/// against the SQL Server application-lock provider. SQL Server-specific behavior lives in the sibling
/// test classes; this class only wires the portable scenarios as facts.
/// </summary>
[Collection<SqlServerDistributedLockFixture>]
public sealed class SqlServerDistributedLockConformanceTests : DistributedLockTestsBase
{
    private readonly ServiceProvider _services;
    private readonly IDistributedLock _provider;
    private readonly string _connectionString;
    private IDistributedLock? _fencedProvider;

    public SqlServerDistributedLockConformanceTests(SqlServerDistributedLockFixture fixture)
    {
        _connectionString = fixture.ConnectionString;
        _services = _CreateServices(enableFencing: false);
        _provider = _services.GetRequiredService<IDistributedLock>();
    }

    protected override IDistributedLock GetLockProvider()
    {
        return _fencedProvider ?? _provider;
    }

    private ServiceProvider _CreateServices(bool enableFencing)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessDistributedLocks(setup =>
            setup
                .ConfigureOptions(options => options.KeyPrefix = $"conformance:{Faker.Random.AlphaNumeric(6)}:")
                .UseSqlServer(options =>
                {
                    options.ConnectionString = _connectionString;
                    // Fencing needs the fence sequence the schema runner creates, so only the token cases turn it on.
                    options.EnableFencing = enableFencing;
                    // A killed session raises no StateChange, so the connection-death cases wait for the probe.
                    options.ConnectionProbeInterval = TimeSpan.FromSeconds(1);
                })
        );

        return services.BuildServiceProvider();
    }

    /// <summary>
    /// Simulates silent connection death for the SQL Server provider by discovering the SPID of the session that
    /// holds the application lock and issuing <c>KILL</c> from a separate admin connection. The held session has no
    /// in-flight command at this point, so only the provider's active liveness probe can surface the loss.
    /// </summary>
    protected override async Task KillLockHoldingConnectionAsync(
        IDistributedLease handle,
        CancellationToken cancellationToken
    )
    {
        await using var admin = new SqlConnection(_connectionString);
        await admin.OpenAsync(cancellationToken);

        // The conformance collection disables parallelization and each test holds a single application lock, so the
        // only granted APPLICATION lock in this fixture's database (other than this admin connection) belongs to the
        // handle under test. The database filter matters: every test fixture on the server holds an owner lock of its
        // own in master, and killing one would let another run's sweep drop that fixture's databases.
        await using var lookup = admin.CreateCommand();
        lookup.CommandText = """
            SELECT TOP (1) request_session_id
            FROM sys.dm_tran_locks
            WHERE resource_type = 'APPLICATION'
              AND request_status = 'GRANT'
              AND resource_database_id = DB_ID()
              AND request_session_id <> @@SPID;
            """;

        var spidResult = await lookup.ExecuteScalarAsync(cancellationToken);
        spidResult.Should().NotBeNull("the lock-holding session must hold a granted application lock");

        var spid = Convert.ToInt32(spidResult, CultureInfo.InvariantCulture);

        await using var kill = admin.CreateCommand();
        // KILL does not accept a parameter; the spid is an int read from the server, so it is safe to inline.
        kill.CommandText = string.Create(CultureInfo.InvariantCulture, $"KILL {spid};");
        await kill.ExecuteNonQueryAsync(cancellationToken);
    }

    protected override async ValueTask DisposeAsyncCore()
    {
        await _services.DisposeAsync();
        await base.DisposeAsyncCore();
    }

    [Fact]
    public override Task should_not_renew_after_lock_holding_connection_dies()
    {
        return base.should_not_renew_after_lock_holding_connection_dies();
    }

    [Fact]
    public override Task should_fire_handle_lost_token_when_lock_holding_connection_dies()
    {
        return base.should_fire_handle_lost_token_when_lock_holding_connection_dies();
    }

    [Fact]
    public override async Task should_issue_greater_fencing_token_after_release_than_any_before()
    {
        await using var fenced = _CreateServices(enableFencing: true);
        await fenced.GetRequiredService<SchemaRunner>().ApplyAsync(AbortToken);
        _fencedProvider = fenced.GetRequiredService<IDistributedLock>();

        await base.should_issue_greater_fencing_token_after_release_than_any_before();
    }
}
