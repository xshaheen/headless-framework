// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Text.RegularExpressions;
using Headless.Context;
using Headless.Coordination;
using Headless.Fencing;
using Headless.Hosting;
using Headless.Hosting.Schema;
using Headless.Jobs;
using Headless.Messaging;
using Headless.Messaging.Persistence;
using Headless.MultiTenancy;
using Headless.Primitives;
using Headless.Reliability;
using Headless.Sql;
using Headless.Testing;
using Headless.UnitOfWork;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Tests;

/// <summary>
/// Adds what a consumer's own EF Core context needs to share a transaction with the raw-SQL Jobs store.
/// </summary>
public interface IJobsApplicationConfigurationFixture : IJobsCoordinationFixture
{
    /// <summary>Wires the EF Core provider for an application context (e.g. <c>db.UseNpgsql(ConnectionString)</c>).</summary>
    void ConfigureStore(DbContextOptionsBuilder db);

    /// <summary>Wires the EF Core provider for an application context with its retrying execution strategy enabled.</summary>
    void ConfigureRetryingStore(DbContextOptionsBuilder db);

    /// <summary>Registers the connection an application shares with its features (e.g. <c>AddPostgreSqlSql</c>).</summary>
    void ConfigureSharedConnection(IServiceCollection services);

    /// <summary>Registers the Jobs store over that shared connection (e.g. <c>jobs.UsePostgreSql()</c>).</summary>
    void ConfigureSharedJobsStore(JobsOptionsBuilder jobs);
}

/// <summary>
/// Provider-neutral contract for a Jobs+Coordination integration fixture. Each leaf fixture owns its own
/// Testcontainers instance (Postgres or SQL Server) and implements these members; all shared host wiring,
/// schema creation, reset, and raw-SQL seeding live in <see cref="JobsCoordinationFixtureExtensions" />.
/// The single container backs both the Jobs operational store (schema <c>jobs</c>) and the Coordination
/// provider (its own <c>coordination_*</c> tables).
/// </summary>
public interface IJobsCoordinationFixture
{
    /// <summary>Connection string to the shared container database.</summary>
    string ConnectionString { get; }

    /// <summary>Wires the Coordination provider for this backend (e.g. <c>setup.UsePostgreSql(ConnectionString)</c>).</summary>
    void ConfigureCoordination(HeadlessCoordinationSetupBuilder setup);

    /// <summary>Registers this backend's raw-SQL Jobs store (e.g. <c>builder.UsePostgreSql(ConnectionString)</c>).</summary>
    /// <param name="builder">The Jobs builder of the host being built.</param>
    /// <param name="interceptor">
    /// Sees what the store sends on its own connections. A backend whose driver publishes no command events refuses it.
    /// </param>
    void ConfigureJobsStore(JobsOptionsBuilder builder, JobsCommandInterceptor? interceptor = null);

    /// <summary>The dialect of this backend's store.</summary>
    ISqlDialect Dialect { get; }

    /// <summary>
    /// The value to bind on a command a test builds itself. SQLite overrides it, because it keeps an id and an instant as
    /// text in the store's own format.
    /// </summary>
    object? ParameterValue(object? value) => value;

    /// <summary>Arms <paramref name="fault" /> for the commits that follow.</summary>
    Task ArmCommitFaultAsync(JobsCommitFault fault, CancellationToken cancellationToken)
    {
        fault.Armed = true;

        return Task.CompletedTask;
    }

    /// <summary>Disarms <paramref name="fault" /> and returns how many commits it failed.</summary>
    Task<int> DisarmCommitFaultAsync(JobsCommitFault fault, CancellationToken cancellationToken)
    {
        fault.Armed = false;

        return Task.FromResult(fault.Attempts);
    }

    /// <summary>Counts the tables named <c>@table</c> in <c>@schema</c>.</summary>
    string CountTablesSql =>
        "SELECT COUNT(*) FROM information_schema.tables WHERE table_schema = @schema AND table_name = @table;";

    /// <summary>Creates a new, unopened provider-specific connection (Npgsql / SqlClient).</summary>
    DbConnection CreateConnection();

    /// <summary>Whether the store supports keyed and idempotent writes; SQLite does not.</summary>
    bool SupportsKeyedAndIdempotency => true;

    /// <summary>Whether the store enforces a function's cluster-wide concurrency limit.</summary>
    bool SupportsClusterConcurrency => true;

    /// <summary>
    /// A deadlock as the provider's driver reports it, which tells the store the server rolled the statement back.
    /// </summary>
    Exception CreateDeadlockFailure() => throw new NotSupportedException("This provider reports no deadlock.");

    /// <summary>A new, unopened connection to another database on the same server.</summary>
    DbConnection CreateOtherDatabaseConnection();

    /// <summary>
    /// Runs <paramref name="operation" /> as a unit of work that owns its transaction on <paramref name="connection" />,
    /// through this backend's <c>IUnitOfWorkFactory.RunAsync</c> overload.
    /// </summary>
    Task<TResult> RunUnitAsync<TResult>(
        IUnitOfWorkFactory factory,
        DbConnection connection,
        Func<IUnitOfWork, CancellationToken, Task<TResult>> operation,
        IsolationLevel isolationLevel,
        CancellationToken cancellationToken
    );

    /// <summary>
    /// Runs <paramref name="operation" /> through this backend's <c>RunAsync</c> overload that opens a connection for
    /// each attempt, the only raw one that rehearses a block.
    /// </summary>
    Task RunReplayableUnitAsync(
        IUnitOfWorkFactory factory,
        Func<IUnitOfWork, CancellationToken, Task> operation,
        CancellationToken cancellationToken
    );

    /// <summary>
    /// The casing the store's tables use on this backend: <see cref="StorageNamingStyle.PascalCase" /> on SQL Server,
    /// <see cref="StorageNamingStyle.SnakeCase" /> elsewhere.
    /// </summary>
    StorageNamingStyle NamingStyle { get; }

    /// <summary>The quoted time-job table of the default schema.</summary>
    string QualifiedTimeJobsTable => _Tables.TimeJobs.Sql;

    /// <summary>The quoted cron-job table of the default schema.</summary>
    string QualifiedCronJobsTable => _Tables.CronJobs.Sql;

    /// <summary>The quoted cron-occurrence table of the default schema.</summary>
    string QualifiedCronJobOccurrencesTable => _Tables.CronJobOccurrences.Sql;

    /// <summary>
    /// Quotes <paramref name="table" /> in <paramref name="schema" /> the way this backend expects. The
    /// <c>Qualified*Table</c> members above are fixed to the default schema; this one lets a scenario that moves the
    /// schema read the tables wherever they actually landed.
    /// </summary>
    string QualifyTable(string schema, string table) => Dialect.Qualify(schema, table);

    /// <summary>SQL that fails any claim which leases a time job whose function is <c>fail-child</c>.</summary>
    string CreateFailingDescendantClaimSql => throw new NotSupportedException();

    /// <summary>SQL that removes what <see cref="CreateFailingDescendantClaimSql" /> created.</summary>
    string DropFailingDescendantClaimSql => throw new NotSupportedException();

    private JobsRelationalTables _Tables => new(Dialect, HeadlessStorageDefaults.Schema);

    /// <summary>Provider SQL expression for "now in UTC" (Postgres: <c>now()</c>; SqlServer: <c>SYSUTCDATETIME()</c>).</summary>
    string UtcNowSqlExpression { get; }

    /// <summary>
    /// Provider SQL expression for the store's UTC instant shifted by <paramref name="seconds"/>, which may be
    /// negative. Lets a seed express "already due" or "not yet due" against the STORE's clock rather than the test
    /// process's, so a seeded position never starts a skew away from what the advance itself would compare against.
    /// </summary>
    string UtcNowOffsetSqlExpression(int seconds);

    /// <summary>
    /// The derived table <c>seed (new_id, due)</c> over <paramref name="rows" />, a comma-separated list of
    /// two-value rows. SQLite overrides it, because it cannot name the columns of a <c>VALUES</c> list in the alias.
    /// </summary>
    string SeedRowsSql(string rows) => $"(VALUES {rows}) AS seed (new_id, due)";

    /// <summary>
    /// The value a seed binds for an instant the store compares. SQLite overrides it, because it compares an instant as
    /// the text the store writes, and a bound <see cref="DateTimeOffset" /> becomes another text.
    /// </summary>
    object InstantParameter(DateTimeOffset instant) => instant;

    /// <summary>
    /// The per-statement server clock the lease SQL compares and stamps with (Postgres: <c>clock_timestamp()</c>;
    /// SqlServer: <c>SYSUTCDATETIME()</c>). A lease reads the clock at each statement rather than at transaction
    /// start.
    /// </summary>
    string LeaseDatabaseClockSql { get; }

    /// <summary>
    /// The clock a transaction reads as its own (Postgres: <c>now()</c>, pinned at transaction start; SqlServer:
    /// <c>GETUTCDATE()</c>), which a stamp taken at statement time must not equal once the transaction has aged.
    /// </summary>
    string TransactionClockSql { get; }

    /// <summary>Provider DDL that drops every Jobs and Coordination table so each test starts empty.</summary>
    string ResetSql { get; }

    /// <summary>
    /// The tables kept from the previous test, or null when every host of this fixture starts on a rebuilt database.
    /// </summary>
    KeptJobsSchema? KeptSchema => null;

    /// <summary>Provider DDL that creates the atomicity probe table if absent and clears its rows.</summary>
    string CreateProbeTableSql { get; }

    /// <summary>Registers the unit-of-work services this backend enlists through (e.g. <c>services.AddUnitOfWork()</c>).</summary>
    void ConfigureUnitOfWork(IServiceCollection services);

    /// <summary>Wires this backend's relational messaging storage against <see cref="ConnectionString" />.</summary>
    void ConfigureMessagingStorage(MessagingSetupBuilder setup);

    /// <summary>
    /// Opens a fresh DI scope on <paramref name="services" />, begins an owned unit of work on a provider connection
    /// through the host's <c>IUnitOfWorkFactory</c>, and runs <paramref name="operation" /> with the scope's
    /// <see cref="IServiceProvider" />, that unit, and the live connection/transaction. Jobs writes that must
    /// enlist go through the unit's receivers (<c>unit.Jobs</c> / <c>unit.TimeJobs&lt;&gt;()</c> /
    /// <c>unit.CronJobs&lt;&gt;()</c>), which write in the SAME transaction the raw SQL below runs in; an injected
    /// manager resolved from the scope writes autonomously. The helper owns commit/rollback: an operation exception
    /// propagates and rolls the unit's transaction back — the regression net (an autonomous write would leave a row
    /// after rollback) relies on this.
    /// </summary>
    Task RunCoordinatedTransactionAsync(
        IServiceProvider services,
        Func<IServiceProvider, IUnitOfWork, DbConnection, DbTransaction, CancellationToken, Task> operation,
        CancellationToken cancellationToken
    );
}

/// <summary>What the database's catalog says about one column.</summary>
public sealed record JobsColumn(int? MaxLength, bool IsNullable, string? Default);

/// <summary>
/// Shared, provider-neutral behavior over <see cref="IJobsCoordinationFixture" />: host bootstrap (Coordination
/// before Jobs), schema creation, database reset, and raw-SQL seed/read of TimeJob rows (raw SQL because
/// <c>TimeJobEntity.Status/Lease</c> have internal setters). Mirrors the Coordination harness's
/// <c>CoordinationFixtureExtensions</c> shape.
/// </summary>
public static partial class JobsCoordinationFixtureExtensions
{
    /// <summary>
    /// Adapts harness SQL to this backend's naming: every double-quoted PascalCase identifier (<c>"LeaseExpiresAt"</c>)
    /// becomes <c>"lease_expires_at"</c> on a snake_case backend and stays as written otherwise. Shared scenarios write
    /// their seed and probe SQL once, in the PascalCase the property names use, and run it on both backends.
    /// </summary>
    public static string Sql(this IJobsCoordinationFixture fixture, string sql) =>
        fixture.NamingStyle is StorageNamingStyle.PascalCase
            ? sql
            : _QuotedPascalIdentifier.Replace(sql, match =>
                "\"" + HeadlessStorageNaming.Apply(fixture.NamingStyle, match.Groups["name"].Value) + "\""
            );

    /// <summary>The columns a Jobs table has in the database, by name.</summary>
    public static async Task<Dictionary<string, JobsColumn>> ReadColumnsAsync(
        this IJobsCoordinationFixture fixture,
        string schema,
        string pascalTable,
        CancellationToken cancellationToken
    )
    {
        var table = fixture.JobsTable(pascalTable);
        var sqlite = string.Equals(fixture.Dialect.ConnectionType.Name, "SqliteConnection", StringComparison.Ordinal);
        await using var connection = fixture.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        // SQLite declares no lengths, and names a table with its schema as a prefix.
        command.CommandText = sqlite
            ? "SELECT name, NULL, \"notnull\" = 0, dflt_value FROM pragma_table_info(@schema || '_' || @table);"
            : "SELECT column_name, character_maximum_length, CASE is_nullable WHEN 'YES' THEN 1 ELSE 0 END, column_default "
                + "FROM information_schema.columns WHERE table_schema = @schema AND table_name = @table;";
        AddParameter(command, "@schema", schema);
        AddParameter(command, "@table", table);
        var columns = new Dictionary<string, JobsColumn>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);

        while (await reader.ReadAsync(cancellationToken))
        {
            columns.Add(
                reader.GetString(0),
                new JobsColumn(
                    await reader.IsDBNullAsync(1, cancellationToken)
                        ? null
                        : Convert.ToInt32(reader.GetValue(1), CultureInfo.InvariantCulture),
                    Convert.ToBoolean(reader.GetValue(2), CultureInfo.InvariantCulture),
                    await reader.IsDBNullAsync(3, cancellationToken) ? null : reader.GetValue(3).ToString()
                )
            );
        }

        return columns;
    }

    /// <summary>The name of a Jobs table on this backend, from its PascalCase default (<c>TimeJobs</c>).</summary>
    public static string JobsTable(this IJobsCoordinationFixture fixture, string pascalTable) =>
        HeadlessStorageNaming.Apply(fixture.NamingStyle, pascalTable);

    [GeneratedRegex(
        "\"(?<name>[A-Z][A-Za-z0-9]*)\"",
        RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture,
        matchTimeoutMilliseconds: 1000
    )]
    private static partial Regex _QuotedPascalIdentifier { get; }

    public const string ClusterName = "jobs-it";

    // Membership thresholds tuned low so a stopped host's liveness expires within seconds (real dead-node
    // recovery), while staying inside the CoordinationOptions validator envelope:
    // Heartbeat < Suspicion < Dead, and DeadRetention >= 2 * Heartbeat.
    public static readonly TimeSpan HeartbeatInterval = TimeSpan.FromMilliseconds(200);
    public static readonly TimeSpan SuspicionThreshold = TimeSpan.FromMilliseconds(600);
    public static readonly TimeSpan DeadThreshold = TimeSpan.FromMilliseconds(1200);
    public static readonly TimeSpan DeadRetentionWindow = TimeSpan.FromMilliseconds(1200);

    // Production-scale thresholds for a host whose scenario never waits for a node to die. On the second-scale ones
    // above, one heartbeat stalled past 1.2 s by a loaded run declares the live node Dead: every later acquire returns
    // nothing because the node has no owner identity, and the dead-owner reclaim hands the node's own Queued rows back
    // to Idle with no owner, so a scenario that reads its claims back sees them undone.
    public static readonly TimeSpan SteadyHeartbeatInterval = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan _SteadySuspicionThreshold = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan _SteadyDeadThreshold = TimeSpan.FromSeconds(30);

    internal static readonly (
        TimeSpan Heartbeat,
        TimeSpan Suspicion,
        TimeSpan Dead,
        TimeSpan DeadRetention
    ) SteadyMembershipTimings = (
        SteadyHeartbeatInterval,
        _SteadySuspicionThreshold,
        _SteadyDeadThreshold,
        _SteadyDeadThreshold
    );

    /// <summary>
    /// Builds (but does not start) a host wired the way a production Jobs node is: a Coordination provider
    /// registered <em>before</em> the durable Jobs store so the require-a-provider check is satisfied. The host runs
    /// on the steady membership profile; pass <paramref name="fastMembership" /> only for a scenario that waits for a
    /// node to die. A crossed self-fence is terminal, so on the second-scale profile one heartbeat a loaded database
    /// stalls past the threshold leaves the host without an owner identity for the rest of the test.
    /// </summary>
    public static IHost BuildHost(
        this IJobsCoordinationFixture fixture,
        string nodeId,
        MembershipLostBehavior lostBehavior = MembershipLostBehavior.StopMembershipOnly,
        TimeProvider? timeProvider = null,
        TimeSpan? leaseDuration = null,
        JobsCommandInterceptor? interceptor = null,
        Action<JobsOptionsBuilder>? configureJobs = null,
        bool runBackgroundServices = false,
        bool fastMembership = false,
        Action<IServiceCollection>? configureServices = null
    ) =>
        _BuildHost(
            fixture,
            nodeId,
            HeadlessStorageDefaults.Schema,
            lostBehavior,
            timeProvider,
            leaseDuration,
            interceptor,
            configureJobs,
            membershipTimings: fastMembership ? null : SteadyMembershipTimings,
            runBackgroundServices: runBackgroundServices,
            configureServices: configureServices
        );

    /// <summary>
    /// Builds a host whose store reports what it sends to <paramref name="interceptor" />, so a test can read the SQL the
    /// production paths actually put on the wire, or fail one of those statements.
    /// </summary>
    public static IHost BuildInterceptedHost(
        this IJobsCoordinationFixture fixture,
        string nodeId,
        JobsCommandInterceptor interceptor,
        TimeSpan? leaseDuration = null,
        TimeProvider? timeProvider = null
    ) =>
        _BuildHost(
            fixture,
            nodeId,
            HeadlessStorageDefaults.Schema,
            MembershipLostBehavior.StopMembershipOnly,
            timeProvider,
            leaseDuration,
            interceptor,
            membershipTimings: SteadyMembershipTimings
        );

    private static HostApplicationBuilder _CreateBaseHostBuilder(
        IJobsCoordinationFixture fixture,
        string nodeId,
        string schema,
        MembershipLostBehavior lostBehavior,
        TimeSpan? leaseDuration = null,
        JobsCommandInterceptor? interceptor = null,
        Action<JobsOptionsBuilder>? configureJobs = null,
        (TimeSpan Heartbeat, TimeSpan Suspicion, TimeSpan Dead, TimeSpan DeadRetention)? membershipTimings = null,
        bool runBackgroundServices = false
    )
    {
        var (heartbeat, suspicion, dead, deadRetention) = membershipTimings
            ?? (HeartbeatInterval, SuspicionThreshold, DeadThreshold, DeadRetentionWindow);

        var builder = Host.CreateApplicationBuilder(
            new HostApplicationBuilderSettings { EnvironmentName = Headless.EnvironmentNames.Test }
        );
        builder.Logging.SetMinimumLevel(LogLevel.Warning);

        // IMPORTANT: Coordination must be registered before Jobs so the durable store's require-a-provider
        // check is satisfied at registration time.
        builder.Services.AddHeadlessHostIdentity(options => options.HostName = nodeId);
        builder.Services.AddHeadlessCoordination(setup =>
        {
            fixture.ConfigureCoordination(setup);
            setup.ConfigureOptions(options =>
            {
                options.ClusterName = ClusterName;
                options.HeartbeatInterval = heartbeat;
                options.SuspicionThreshold = suspicion;
                options.DeadThreshold = dead;
                options.DeadRetentionWindow = deadRetention;
                // Fence at DeadThreshold, where these hosts fenced before the margin existed: their 200ms beats against
                // a loaded database container can stall past the derived 1s fence and stop stamping mid-test, and
                // these hosts exercise claims and stamping, not the margin.
                options.SelfFenceMargin = TimeSpan.Zero;
                options.MembershipLostBehavior = lostBehavior;
            });
        });

        builder.Services.AddHeadlessJobs(options =>
        {
            // The scheduler is disabled so it never races the tests' direct persistence calls. Dead-node recovery
            // is driven by the MembershipRecoveryBridge + coordination heartbeat, both of which still run. A scenario
            // that needs a job to actually execute opts in with runBackgroundServices.
            if (!runBackgroundServices)
            {
                options.DisableBackgroundServices();
            }

            options.DefaultFailurePolicy<NoRetryFailurePolicy>().AddModule<CoordinatedJobsModule>();
            configureJobs?.Invoke(options);
            options.ConfigureStorage(storage => storage.Schema = schema);
            if (leaseDuration is not null)
            {
                options.ConfigureScheduler(scheduler => scheduler.LeaseDuration = leaseDuration.Value);
            }

            fixture.ConfigureJobsStore(options, interceptor);
        });

        // A coordinated unit runs on the caller's connection, so a fixture traces that one for the same interceptor.
        if (interceptor is not null)
        {
            builder.Services.AddSingleton(interceptor);
        }

        builder.Services.AddSingleton<JobsTestDbFactory>();
        builder.Services.AddScoped(JobsTestDb.For);

        return builder;
    }

    private static IHost _BuildHost(
        IJobsCoordinationFixture fixture,
        string nodeId,
        string schema,
        MembershipLostBehavior lostBehavior,
        TimeProvider? timeProvider,
        TimeSpan? leaseDuration = null,
        JobsCommandInterceptor? interceptor = null,
        Action<JobsOptionsBuilder>? configureJobs = null,
        (TimeSpan Heartbeat, TimeSpan Suspicion, TimeSpan Dead, TimeSpan DeadRetention)? membershipTimings = null,
        bool runBackgroundServices = false,
        Action<IServiceCollection>? configureServices = null
    )
    {
        var builder = _CreateBaseHostBuilder(
            fixture,
            nodeId,
            schema,
            lostBehavior,
            leaseDuration,
            interceptor,
            configureJobs: configureJobs,
            membershipTimings: membershipTimings,
            runBackgroundServices: runBackgroundServices
        );

        // Lets a test inject a deliberately skewed clock to prove the lease-expiry path reads the DB clock, not
        // this node's TimeProvider (#316 clock-skew). Registered last so it wins over the framework's default.
        if (timeProvider is not null)
        {
            builder.Services.AddSingleton(timeProvider);
        }

        configureServices?.Invoke(builder.Services);
        builder.Services.AddDeployStepsOnStartup();
        return builder.Build();
    }

    /// <summary>The time-job function the coordinated-enqueue conformance scenarios enqueue against.</summary>
    public const string CoordinatedFunctionName = "Coordinated_Enqueue_Sample";

    /// <summary>The typed function scheduled through <see cref="IJobScheduler" /> by facade conformance scenarios.</summary>
    public const string CoordinatedFacadeFunctionName = "Coordinated_Facade_Enqueue_Sample";

    /// <summary>A function that reports progress <see cref="ProgressReports" /> times in a tight loop, then succeeds.</summary>
    public const string CoordinatedProgressFunctionName = "Coordinated_Progress_Sample";

    /// <summary>How many progress reports <see cref="CoordinatedProgressFunctionName" /> makes.</summary>
    public const int ProgressReports = 200;

    /// <summary>
    /// Builds (but does not start) a host wired like <see cref="BuildHost" /> plus the unit-of-work provider, so the
    /// <c>JobsManagerFacade</c> coordinated-enqueue path is active and <c>RunCoordinatedTransactionAsync</c> can
    /// enlist. A test time-job function is registered before the host's startup <c>Build()</c> so <c>AddAsync</c>
    /// validation passes (empty cron expression so the startup seeder ignores it).
    /// </summary>
    public static IHost BuildCoordinatedEnqueueHost(
        this IJobsCoordinationFixture fixture,
        string nodeId,
        bool includeMessaging = false,
        JobsSideEffectsProbe? sideEffectsProbe = null,
        Action<IServiceCollection>? configureServices = null,
        JobsCommandInterceptor? interceptor = null,
        TimeProvider? timeProvider = null
    )
    {
        return _BuildCoordinatedEnqueueHost(
            fixture,
            nodeId,
            interceptor,
            includeMessaging,
            sideEffectsProbe,
            timeProvider: timeProvider,
            configureServices: configureServices
        );
    }

    /// <summary>
    /// Builds the coordinated-enqueue host with the Jobs tenancy seam enabled (<c>PropagateTenant</c>) plus a
    /// consumer-supplied ambient <see cref="ICurrentTenant" /> so an integration test can prove schedule-time ambient
    /// capture flows through the middleware into the persisted row. The consumer-supplied tenant also satisfies the
    /// Jobs propagation startup validator's "a real tenant source is present" check.
    /// </summary>
    public static IHost BuildTenantPropagationEnqueueHost(this IJobsCoordinationFixture fixture, string nodeId)
    {
        return _BuildCoordinatedEnqueueHost(fixture, nodeId, enableTenantPropagation: true);
    }

    /// <summary>
    /// Builds the coordinated-enqueue host with every Jobs table mapped into <paramref name="schema" /> through the
    /// feature-owned storage option, so a scenario can assert where the tables actually landed.
    /// </summary>
    public static Task RunUnitAsync(
        this IJobsCoordinationFixture fixture,
        IServiceProvider services,
        DbConnection connection,
        Func<IUnitOfWork, DbConnection, DbTransaction, CancellationToken, Task> operation,
        CancellationToken cancellationToken,
        IsolationLevel isolationLevel = IsolationLevel.ReadCommitted
    )
    {
        return fixture.RunUnitAsync(
            services.GetRequiredService<IUnitOfWorkFactory>(),
            connection,
            async (unit, ct) =>
            {
                var resource = (IRelationalUnitOfWorkResource)unit.Resource!;
                await operation(unit, resource.Connection, resource.Transaction, ct);

                return true;
            },
            isolationLevel,
            cancellationToken
        );
    }

    public static IHost BuildCustomSchemaEnqueueHost(
        this IJobsCoordinationFixture fixture,
        string nodeId,
        string schema
    )
    {
        return _BuildCoordinatedEnqueueHost(fixture, nodeId, schema: schema);
    }

    private static IHost _BuildCoordinatedEnqueueHost(
        IJobsCoordinationFixture fixture,
        string nodeId,
        JobsCommandInterceptor? interceptor = null,
        bool includeMessaging = false,
        JobsSideEffectsProbe? sideEffectsProbe = null,
        bool enableTenantPropagation = false,
        TimeProvider? timeProvider = null,
        Action<IServiceCollection>? configureServices = null,
        string schema = HeadlessStorageDefaults.Schema
    )
    {
        // No enqueue scenario waits for a node to die, so these hosts run the steady profile: on the second-scale one,
        // a heartbeat stalled past 1.2 s by a loaded run declares the live node Dead, the store rejects its identity,
        // and the node self-fences and stops the host while it is still starting.
        var builder = _CreateBaseHostBuilder(
            fixture,
            nodeId,
            schema,
            MembershipLostBehavior.StopMembershipOnly,
            interceptor: interceptor,
            membershipTimings: SteadyMembershipTimings
        );

        if (sideEffectsProbe is not null)
        {
            builder.Services.AddSingleton<IJobsHostScheduler>(sideEffectsProbe);
            builder.Services.AddSingleton<IJobsNotificationHubSender>(sideEffectsProbe);
        }

        if (includeMessaging)
        {
            builder.Services.AddHeadlessMessaging(setup =>
            {
                setup.UseInMemory();
                fixture.ConfigureMessagingStorage(setup);
            });
        }

        // AddUnitOfWork() is idempotent: this registers the scoped IUnitOfWorkFactory the JobsManagerFacade
        // resolves .Current from, and RunCoordinatedTransactionAsync begins the unit through the same manager type.
        fixture.ConfigureUnitOfWork(builder.Services);

        // Same purpose as on BuildHost: a deliberately skewed node clock, so a write that is supposed to be anchored
        // on the STORE's instant cannot pass by accidentally agreeing with this process's clock.
        if (timeProvider is not null)
        {
            builder.Services.AddSingleton(timeProvider);
        }

        if (enableTenantPropagation)
        {
            // Registered after AddHeadlessJobs (last-wins over the framework CurrentTenant fallback) so both the schedule
            // middleware and the test resolve THIS ambient tenant. Being neither CurrentTenant nor NullCurrentTenant, it
            // is the "real tenant source" the propagation startup validator requires, so StartAsync does not error.
            builder.Services.AddSingleton<ICurrentTenant, HarnessAmbientCurrentTenant>();
            builder.AddHeadlessTenancy(tenancy => tenancy.Jobs(jobs => jobs.PropagateTenant()));
        }

        configureServices?.Invoke(builder.Services);
        builder.Services.AddDeployStepsOnStartup();
        return builder.Build();
    }

    /// <summary>Resets the database, builds a host, creates the Jobs schema, and starts it, returning an auto-stopping handle.</summary>
    public static Task<StartedJobsHost> StartHostAsync(
        this IJobsCoordinationFixture fixture,
        string nodeId,
        CancellationToken cancellationToken
    ) => fixture.StartHostAsync(nodeId, resetDatabase: true, cancellationToken: cancellationToken);

    /// <summary>Builds and optionally resets, creates schema, starts, and prepares a Jobs host handle that stops and disposes on <c>await using</c>.</summary>
    public static Task<StartedJobsHost> StartHostAsync(
        this IJobsCoordinationFixture fixture,
        string nodeId,
        bool resetDatabase = true,
        bool createSchema = true,
        bool start = true,
        bool waitForStampOwner = false,
        bool stopBackgroundRecovery = false,
        MembershipLostBehavior lostBehavior = MembershipLostBehavior.StopMembershipOnly,
        TimeProvider? timeProvider = null,
        TimeSpan? leaseDuration = null,
        JobsCommandInterceptor? interceptor = null,
        Action<JobsOptionsBuilder>? configureJobs = null,
        bool runBackgroundServices = false,
        bool fastMembership = false,
        Action<IServiceCollection>? configureServices = null,
        CancellationToken cancellationToken = default
    ) =>
        _BootstrapHostAsync(
            fixture,
            () =>
                fixture.BuildHost(
                    nodeId,
                    lostBehavior,
                    timeProvider,
                    leaseDuration,
                    interceptor,
                    configureJobs,
                    runBackgroundServices,
                    fastMembership,
                    configureServices
                ),
            resetDatabase,
            createSchema,
            start,
            waitForStampOwner,
            stopBackgroundRecovery,
            cancellationToken
        );

    /// <summary>Starts an additional peer or restarted host against the already-reset database and existing schema.</summary>
    public static Task<StartedJobsHost> StartPeerHostAsync(
        this IJobsCoordinationFixture fixture,
        string nodeId,
        CancellationToken cancellationToken
    ) =>
        fixture.StartHostAsync(nodeId, resetDatabase: false, createSchema: false, cancellationToken: cancellationToken);

    /// <summary>Starts an additional peer or restarted host with custom options against the existing schema.</summary>
    public static Task<StartedJobsHost> StartPeerHostAsync(
        this IJobsCoordinationFixture fixture,
        string nodeId,
        bool start = true,
        bool waitForStampOwner = false,
        bool fastMembership = false,
        CancellationToken cancellationToken = default
    ) =>
        fixture.StartHostAsync(
            nodeId,
            resetDatabase: false,
            createSchema: false,
            start: start,
            waitForStampOwner: waitForStampOwner,
            fastMembership: fastMembership,
            cancellationToken: cancellationToken
        );

    /// <summary>Builds and optionally starts an intercepted host whose store commands are observed by <paramref name="interceptor" />.</summary>
    public static Task<StartedJobsHost> StartInterceptedHostAsync(
        this IJobsCoordinationFixture fixture,
        string nodeId,
        JobsCommandInterceptor interceptor,
        TimeSpan? leaseDuration = null,
        TimeProvider? timeProvider = null,
        bool resetDatabase = true,
        bool createSchema = true,
        bool start = true,
        CancellationToken cancellationToken = default
    ) =>
        _BootstrapHostAsync(
            fixture,
            () => fixture.BuildInterceptedHost(nodeId, interceptor, leaseDuration, timeProvider),
            resetDatabase,
            createSchema,
            start,
            waitForStampOwner: false,
            stopBackgroundRecovery: false,
            cancellationToken
        );

    /// <summary>Resets the database, builds and starts a coordinated-enqueue host, optionally creating the probe table.</summary>
    internal static Task<StartedJobsHost> StartCoordinatedEnqueueHostAsync(
        this IJobsCoordinationFixture fixture,
        string nodeId,
        bool createProbeTable = false,
        bool includeMessaging = false,
        JobsSideEffectsProbe? sideEffectsProbe = null,
        Action<IServiceCollection>? configureServices = null,
        CancellationToken cancellationToken = default
    ) =>
        _BootstrapHostAsync(
            fixture,
            () => fixture.BuildCoordinatedEnqueueHost(nodeId, includeMessaging, sideEffectsProbe, configureServices),
            resetDatabase: true,
            createSchema: true,
            start: true,
            waitForStampOwner: false,
            stopBackgroundRecovery: false,
            cancellationToken: cancellationToken,
            createProbeTable: createProbeTable
        );

    private static async Task<StartedJobsHost> _BootstrapHostAsync(
        IJobsCoordinationFixture fixture,
        Func<IHost> buildHost,
        bool resetDatabase,
        bool createSchema,
        bool start,
        bool waitForStampOwner,
        bool stopBackgroundRecovery,
        CancellationToken cancellationToken,
        bool createProbeTable = false
    )
    {
        var handle = new StartedJobsHost(buildHost(), started: false);
        try
        {
            var keptSchema = resetDatabase && createSchema ? fixture.KeptSchema : null;
            var kept =
                keptSchema is not null
                && await keptSchema.TryEmptyAsync(
                    fixture,
                    KeptJobsSchema.Tables.Of(handle.Host, createProbeTable),
                    cancellationToken
                );
            if (resetDatabase && !kept)
            {
                await fixture.ResetDatabaseAsync(cancellationToken);
            }

            if (createSchema && !kept)
            {
                await CreateJobsSchemaAsync(handle.Host, cancellationToken);
            }

            if (start)
            {
                await handle.Host.StartAsync(cancellationToken);
                handle.MarkStarted();
            }

            if (createProbeTable && !kept)
            {
                await fixture.CreateProbeTableAsync(cancellationToken);
            }

            if (keptSchema is not null && !kept)
            {
                await keptSchema.KeepAsync(fixture, cancellationToken);
            }

            if (stopBackgroundRecovery)
            {
                foreach (var service in handle.Services.GetServices<IHostedService>())
                {
                    if (service is IDeadOwnerRecoveryBridge)
                    {
                        await service.StopAsync(cancellationToken);
                    }
                }
            }

            if (waitForStampOwner)
            {
                await WaitForStampOwnerAsync(handle.Host, cancellationToken);
            }

            return handle;
        }
        catch
        {
            await handle.DisposeAsync();
            throw;
        }
    }

    /// <summary>Executes a provider-adapted SQL statement (double-quoted PascalCase identifiers adapted via <see cref="Sql" />).</summary>
    public static Task<int> ExecuteSqlAsync(
        this IJobsCoordinationFixture fixture,
        string sql,
        CancellationToken cancellationToken,
        params (string Name, object? Value)[] parameters
    ) =>
        _WithCommandAsync(
            fixture,
            fixture.Sql(sql),
            static (cmd, ct) => cmd.ExecuteNonQueryAsync(ct),
            parameters,
            cancellationToken
        );

    /// <summary>Reads the store's current UTC instant on a fresh connection.</summary>
    public static async Task<DateTimeOffset> ReadStoreUtcNowAsync(
        this IJobsCoordinationFixture fixture,
        CancellationToken cancellationToken
    ) =>
        await _ExecuteScalarRawAsync(fixture, $"SELECT {fixture.UtcNowSqlExpression};", cancellationToken) switch
        {
            DateTime instant => new DateTimeOffset(DateTime.SpecifyKind(instant, DateTimeKind.Utc), TimeSpan.Zero),
            DateTimeOffset instant => instant,
            // SQLite has no time type: its clock is UTC text.
            string instant => DateTimeOffset.Parse(
                instant,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal
            ),
            _ => throw new InvalidOperationException("The fixture's server UTC expression did not return an instant."),
        };

    /// <summary>Reads a single row from a provider-adapted SQL query, throwing when no row matches.</summary>
    public static Task<T> QuerySingleRowAsync<T>(
        this IJobsCoordinationFixture fixture,
        string sql,
        Func<DbDataReader, CancellationToken, Task<T>> map,
        string notFoundMessage,
        CancellationToken cancellationToken,
        params (string Name, object? Value)[] parameters
    ) =>
        _ReadWithCommandAsync(
            fixture,
            fixture.Sql(sql),
            async (command, ct) =>
            {
                await using var reader = await command.ExecuteReaderAsync(ct);
                if (!await reader.ReadAsync(ct))
                {
                    throw new InvalidOperationException(notFoundMessage);
                }

                return await map(reader, ct);
            },
            parameters,
            cancellationToken
        );

    /// <summary>Reads all rows from a provider-adapted SQL query.</summary>
    public static Task<List<T>> QueryRowsAsync<T>(
        this IJobsCoordinationFixture fixture,
        string sql,
        Func<DbDataReader, CancellationToken, Task<T>> map,
        CancellationToken cancellationToken,
        params (string Name, object? Value)[] parameters
    ) =>
        _ReadWithCommandAsync(
            fixture,
            fixture.Sql(sql),
            async (command, ct) =>
            {
                await using var reader = await command.ExecuteReaderAsync(ct);
                var rows = new List<T>();
                while (await reader.ReadAsync(ct))
                {
                    rows.Add(await map(reader, ct));
                }

                return rows;
            },
            parameters,
            cancellationToken
        );

    private static Task<int> _ExecuteNonQueryRawAsync(
        IJobsCoordinationFixture fixture,
        string sql,
        CancellationToken cancellationToken,
        params (string Name, object? Value)[] parameters
    ) =>
        _WithCommandAsync(
            fixture,
            sql,
            static (cmd, ct) => cmd.ExecuteNonQueryAsync(ct),
            parameters,
            cancellationToken
        );

    private static Task<object?> _ExecuteScalarRawAsync(
        IJobsCoordinationFixture fixture,
        string sql,
        CancellationToken cancellationToken,
        params (string Name, object? Value)[] parameters
    ) =>
        _ReadWithCommandAsync(
            fixture,
            sql,
            static (cmd, ct) => cmd.ExecuteScalarAsync(ct),
            parameters,
            cancellationToken
        );

    private static async Task<T> _WithCommandAsync<T>(
        IJobsCoordinationFixture fixture,
        string sql,
        Func<DbCommand, CancellationToken, Task<T>> execute,
        (string Name, object? Value)[] parameters,
        CancellationToken cancellationToken
    )
    {
        await using var connection = fixture.CreateConnection();
        await connection.OpenAsync(cancellationToken);

        return await _ExecuteOnAsync(fixture, connection, sql, execute, parameters, cancellationToken);
    }

    // SQL Server without read-committed snapshot can pick a read as the deadlock victim against the scheduler's
    // writes, so a scenario that polls a live row repeats the read, as the store does for its own. Reads only: a
    // write that hit a transient fault may already have applied.
    private static Task<T> _ReadWithCommandAsync<T>(
        IJobsCoordinationFixture fixture,
        string sql,
        Func<DbCommand, CancellationToken, Task<T>> execute,
        (string Name, object? Value)[] parameters,
        CancellationToken cancellationToken
    ) =>
        SqlAutonomousRead
            .RunAsync(
                "jobs_tests.read",
                fixture.CreateConnection,
                (connection, ct) => _ExecuteOnAsync(fixture, connection, sql, execute, parameters, ct),
                TimeProvider.System,
                cancellationToken
            )
            .AsTask();

    private static async Task<T> _ExecuteOnAsync<T>(
        IJobsCoordinationFixture fixture,
        DbConnection connection,
        string sql,
        Func<DbCommand, CancellationToken, Task<T>> execute,
        (string Name, object? Value)[] parameters,
        CancellationToken cancellationToken
    )
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            AddParameter(command, name, fixture.ParameterValue(value));
        }

        return await execute(command, cancellationToken);
    }

    /// <summary>Creates the atomicity probe table (outside any coordinated transaction) and clears its rows.</summary>
    public static Task CreateProbeTableAsync(
        this IJobsCoordinationFixture fixture,
        CancellationToken cancellationToken
    ) => _ExecuteNonQueryRawAsync(fixture, fixture.CreateProbeTableSql, cancellationToken);

    /// <summary>Inserts one probe row inside the supplied coordinated transaction (a stand-in domain write).</summary>
    public static async Task InsertProbeRowAsync(
        DbConnection connection,
        DbTransaction transaction,
        CancellationToken cancellationToken
    )
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "INSERT INTO jobs_probe (id) VALUES (1);";
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>Counts probe rows on an independent connection (observes committed state only).</summary>
    public static Task<int> CountProbeRowsAsync(
        this IJobsCoordinationFixture fixture,
        CancellationToken cancellationToken
    ) => _CountAsync(fixture, "SELECT COUNT(*) FROM jobs_probe;", cancellationToken);

    /// <summary>Counts TimeJob rows on an independent connection (observes committed state only).</summary>
    public static Task<int> CountTimeJobsAsync(
        this IJobsCoordinationFixture fixture,
        CancellationToken cancellationToken
    ) => _CountAsync(fixture, $"SELECT COUNT(*) FROM {fixture.QualifiedTimeJobsTable};", cancellationToken);

    /// <summary>Counts CronJob rows on an independent connection (observes committed state only).</summary>
    public static Task<int> CountCronJobsAsync(
        this IJobsCoordinationFixture fixture,
        CancellationToken cancellationToken
    ) => _CountAsync(fixture, $"SELECT COUNT(*) FROM {fixture.QualifiedCronJobsTable};", cancellationToken);

    /// <summary>Counts CronJobOccurrence rows on an independent connection.</summary>
    public static Task<int> CountCronOccurrencesAsync(
        this IJobsCoordinationFixture fixture,
        CancellationToken cancellationToken
    ) => _CountAsync(fixture, $"SELECT COUNT(*) FROM {fixture.QualifiedCronJobOccurrencesTable};", cancellationToken);

    /// <summary>Counts published outbox rows on an independent connection (observes committed state only).</summary>
    public static Task<int> CountPublishedMessagesAsync(
        this IJobsCoordinationFixture fixture,
        IServiceProvider services,
        CancellationToken cancellationToken
    )
    {
        var table = services.GetRequiredService<IStorageTableNames>().GetPublishedTableName();
        return _CountAsync(fixture, $"SELECT COUNT(*) FROM {table};", cancellationToken);
    }

    /// <summary>The non-default schema the storage-option conformance scenario maps every Jobs table into.</summary>
    public const string CustomSchemaName = "jobs_custom";

    /// <summary>
    /// Whether the Jobs table <paramref name="table" /> (its PascalCase default name, converted to this backend's
    /// naming) exists in <paramref name="schema" />, asked of the server's own catalog.
    /// </summary>
    public static async Task<bool> TableExistsAsync(
        this IJobsCoordinationFixture fixture,
        string schema,
        string table,
        CancellationToken cancellationToken
    )
    {
        var scalar = await _ExecuteScalarRawAsync(
            fixture,
            fixture.CountTablesSql,
            cancellationToken,
            ("@schema", schema),
            ("@table", fixture.JobsTable(table))
        );

        return Convert.ToInt32(scalar, CultureInfo.InvariantCulture) > 0;
    }

    /// <summary>
    /// Counts rows in a Jobs table, named by its PascalCase default, in <paramref name="schema" /> on an independent
    /// connection.
    /// </summary>
    public static Task<int> CountRowsAsync(
        this IJobsCoordinationFixture fixture,
        string schema,
        string table,
        CancellationToken cancellationToken
    ) =>
        _CountAsync(
            fixture,
            $"SELECT COUNT(*) FROM {fixture.QualifyTable(schema, fixture.JobsTable(table))};",
            cancellationToken
        );

    private static async Task<int> _CountAsync(
        IJobsCoordinationFixture fixture,
        string sql,
        CancellationToken cancellationToken
    )
    {
        var scalar = await _ExecuteScalarRawAsync(fixture, sql, cancellationToken);
        return Convert.ToInt32(scalar, CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Creates the Jobs tables, and those of every other feature the host registered, as a deploy step does.
    /// </summary>
    public static Task CreateJobsSchemaAsync(IHost host, CancellationToken cancellationToken) =>
        new SchemaRunner(host.Services.GetServices<SchemaContribution>()).ApplyAsync(cancellationToken);

    /// <summary>
    /// Waits until the started host's node holds a stamp owner. A claim returns nothing, without opening a transaction,
    /// while <see cref="IJobsOwnerIdentity.TryGetStampOwner" /> is false (registration pending, or membership lost to a
    /// heartbeat stalled past the dead threshold), so a scenario that needs the claim to run must not start before it.
    /// </summary>
    public static async Task WaitForStampOwnerAsync(IHost host, CancellationToken cancellationToken)
    {
        var ownerIdentity = host.Services.GetRequiredService<IJobsOwnerIdentity>();

        await Eventually.UntilAsync(
            () => ownerIdentity.TryGetStampOwner(out _),
            TimeSpan.FromSeconds(30),
            HeartbeatInterval / 4,
            cancellationToken: cancellationToken,
            conditionExpression: "the node to hold a stamp owner"
        );
    }

    /// <summary>Creates the tables of an application's own EF Core context.</summary>
    public static async Task CreateContextTablesAsync<TDbContext>(IHost host, CancellationToken cancellationToken)
        where TDbContext : DbContext
    {
        await using var scope = host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TDbContext>();
        var creator = (RelationalDatabaseCreator)db.GetService<IDatabaseCreator>();
        await creator.CreateTablesAsync(cancellationToken);
    }

    /// <summary>Drops every Jobs and Coordination table so each test starts from an empty database.</summary>
    public static Task ResetDatabaseAsync(this IJobsCoordinationFixture fixture, CancellationToken cancellationToken) =>
        _ExecuteNonQueryRawAsync(fixture, fixture.ResetSql, cancellationToken);

    /// <summary>Inserts a TimeJob row with an exact status/owner — bypasses the entity's internal setters.</summary>
    /// <remarks>
    /// <paramref name="ownerId"/> and <paramref name="lockedUntil"/> map onto the lease as <see cref="SeedLease"/>
    /// describes; every held row is seeded at generation 1.
    /// </remarks>
    public static Task SeedTimeJobAsync(
        this IJobsCoordinationFixture fixture,
        Guid id,
        string function,
        int status,
        string? ownerId,
        CancellationToken cancellationToken,
        NodeDeathPolicy onNodeDeath = NodeDeathPolicy.Retry,
        DateTimeOffset? lockedUntil = null,
        DateTimeOffset? scheduledAt = null
    )
    {
        // Status and OnNodeDeath persist as enum names, so seed the names, not ordinals.
        var lease = SeedLease((JobStatus)status, ownerId, lockedUntil);
        return fixture.ExecuteSqlAsync(
            $"INSERT INTO {fixture.QualifiedTimeJobsTable} ({_InsertColumns}, \"ContractVersion\", \"ScheduledAt\") "
                + "VALUES (@id, @function, @function, @status, "
                + $"{fixture.UtcNowSqlExpression}, {fixture.UtcNowSqlExpression}, 0, 0, 0, @onNodeDeath, {_LeaseValues}, '1', "
                + "@scheduledAt);",
            cancellationToken,
            [
                ("@id", id),
                ("@function", function),
                ("@status", ((JobStatus)status).ToString()),
                ("@onNodeDeath", onNodeDeath.ToString()),
                .. _LeaseParameters(lease),
                ("@scheduledAt", scheduledAt is { } due ? fixture.InstantParameter(due) : null),
            ]
        );
    }

    /// <summary>Inserts a CronJob row with an explicit node-death policy (FK target for seeded occurrences).</summary>
    /// <param name="isPaused">Whether the definition is seeded paused — the advance fence rejects a paused row.</param>
    /// <param name="scheduleRevision">The definition version the advance fence must be given to succeed.</param>
    /// <param name="reconciledThroughOffsetSeconds">
    /// The schedule watermark, as an offset from the STORE's current instant (negative = in the past). Defaults to the
    /// store's instant, matching the rule that every definition carries a position from the moment it is created —
    /// never a zero watermark, which would read as "infinitely behind" and manufacture a backlog nothing ever missed.
    /// </param>
    /// <param name="nextDueOffsetSeconds">
    /// The dispatch projection, as an offset from the store's instant. Defaults to one minute out, so a definition
    /// seeded by an unrelated test is not incidentally due. Pass a negative value to seed an already-due definition.
    /// </param>
    /// <param name="initIdentifier">
    /// The seed marker, or <see langword="null"/> for a runtime row. Pass a seed owner's marker to stand in for a row
    /// that owner seeded.
    /// </param>
    /// <remarks>
    /// The position, grace, and policy columns are non-nullable with no column default to fall back on, so this explicit
    /// column list must carry them. Grace and policy are seeded at the entity's own
    /// CLR defaults so a seeded row matches what inserting a fresh entity would persist.
    /// <para>
    /// The position is expressed as an offset evaluated by the STORE rather than as a bound instant: that keeps the
    /// seed on the same clock the advance compares against, and sidesteps binding a <c>Kind</c>-bearing instant to a
    /// <c>timestamptz</c> column. Read the resulting values back with <see cref="ReadCronSchedulePositionAsync"/>.
    /// </para>
    /// </remarks>
    public static Task SeedCronJobAsync(
        this IJobsCoordinationFixture fixture,
        Guid id,
        string function,
        string expression,
        NodeDeathPolicy onNodeDeath,
        CancellationToken cancellationToken,
        bool isPaused = false,
        long scheduleRevision = 0L,
        int reconciledThroughOffsetSeconds = 0,
        int nextDueOffsetSeconds = 60,
        CronOverlapPolicy onOverlap = CronOverlapPolicy.Allow,
        string? initIdentifier = null
    ) =>
        fixture.ExecuteSqlAsync(
            $"INSERT INTO {fixture.QualifiedCronJobsTable} ({_CronInsertColumns}, \"ContractVersion\", \"OnOverlap\", \"InitIdentifier\") "
                + "VALUES (@id, @function, @function, @expression, @timeZoneId, @isPaused, @scheduleRevision, 0, "
                + $"{fixture.UtcNowSqlExpression}, {fixture.UtcNowSqlExpression}, @onNodeDeath, "
                + $"{fixture.UtcNowOffsetSqlExpression(reconciledThroughOffsetSeconds)}, "
                + $"{fixture.UtcNowOffsetSqlExpression(nextDueOffsetSeconds)}, "
                + "@missedRunGraceSeconds, @onMissedRun, '1', @onOverlap, @initIdentifier);",
            cancellationToken,
            ("@initIdentifier", initIdentifier),
            ("@id", id),
            ("@function", function),
            ("@expression", expression),
            ("@timeZoneId", null),
            ("@isPaused", isPaused),
            ("@scheduleRevision", scheduleRevision),
            ("@onNodeDeath", onNodeDeath.ToString()),
            ("@missedRunGraceSeconds", 0),
            ("@onMissedRun", nameof(MissedRunPolicy.Coalesce)),
            ("@onOverlap", onOverlap.ToString())
        );

    /// <summary>Reads back a definition's persisted schedule position, bypassing the entity's internal setters.</summary>
    public static Task<CronSchedulePosition> ReadCronSchedulePositionAsync(
        this IJobsCoordinationFixture fixture,
        Guid cronJobId,
        CancellationToken cancellationToken
    ) =>
        fixture.QuerySingleRowAsync(
            $"SELECT \"ReconciledThrough\", \"NextDueAt\" FROM {fixture.QualifiedCronJobsTable} WHERE \"Id\" = @id;",
            static (reader, _) =>
                Task.FromResult(
                    new CronSchedulePosition(
                        reader.GetFieldValue<DateTimeOffset>(0),
                        reader.GetFieldValue<DateTimeOffset>(1)
                    )
                ),
            "the seeded cron definition must exist",
            cancellationToken,
            ("@id", cronJobId)
        );

    /// <summary>
    /// Inserts a CronJobOccurrence row with an exact status/owner/lease — bypasses the entity's internal setters.
    /// <paramref name="ownerId"/> and <paramref name="lockedUntil"/> map onto the lease as <see cref="SeedLease"/>
    /// describes. Requires a parent CronJob (FK <c>CronJobId</c>) to already exist (seed it via <see cref="SeedCronJobAsync" />).
    /// </summary>
    /// <param name="skippedReason">
    /// The retirement reason a <see cref="JobStatus.Skipped" /> row carries. Display text only: two producers write
    /// the identical string "Cron definition updated" yet owe opposite accounting answers, which is why the rule
    /// reads <paramref name="disposition" /> instead. Seeded so a row still LOOKS like the production one.
    /// </param>
    /// <param name="disposition">
    /// The typed accounting disposition — the sole input to the occupied-instant rule. Defaults to
    /// <see cref="CronOccurrenceDisposition.Accounted" />, matching every ordinary producer.
    /// </param>
    /// <param name="rawStatus">
    /// Writes this string into the Status column verbatim instead of <paramref name="status" />'s enum name. The
    /// only way to seed a value a newer binary could have written, which the rule must fail closed on rather than
    /// throw over — an enum parameter cannot express it.
    /// </param>
    /// <param name="createdAtOffsetSeconds">
    /// Stamps <c>CreatedAt</c>/<c>UpdatedAt</c> at the store clock shifted by this many seconds instead of at the
    /// store clock itself. Required whenever a test depends on the RELATIVE creation order of rows sharing an
    /// instant: <c>SYSUTCDATETIME()</c> can return the same value for two consecutive inserts, and the tie then falls
    /// to a random <c>Id</c>, which makes the read a coin flip rather than an assertion.
    /// </param>
    public static async Task SeedCronOccurrenceAsync(
        this IJobsCoordinationFixture fixture,
        Guid id,
        Guid cronJobId,
        int status,
        string? ownerId,
        NodeDeathPolicy onNodeDeath,
        DateTimeOffset? lockedUntil,
        DateTimeOffset scheduledAt,
        CancellationToken cancellationToken,
        string? skippedReason = null,
        CronOccurrenceDisposition disposition = CronOccurrenceDisposition.Accounted,
        string? rawStatus = null,
        int? createdAtOffsetSeconds = null
    )
    {
        await using var connection = fixture.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await using var command = _CreateCronOccurrenceInsert(
            fixture,
            connection,
            id,
            cronJobId,
            status,
            ownerId,
            onNodeDeath,
            lockedUntil,
            scheduledAt,
            skippedReason,
            disposition,
            rawStatus,
            createdAtOffsetSeconds
        );

        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>
    /// Inserts many idle, unowned CronJobOccurrence rows of one cron job over one connection and one transaction, each
    /// row exactly as <see cref="SeedCronOccurrenceAsync" /> writes it. For a test whose subject is one call over many
    /// rows, where a connection and a commit per row would only add setup time. The rows share the transaction, so on
    /// a store whose clock expression reads the transaction's start they also share <c>CreatedAt</c> and
    /// <c>UpdatedAt</c>.
    /// </summary>
    public static async Task SeedIdleCronOccurrencesAsync(
        this IJobsCoordinationFixture fixture,
        Guid cronJobId,
        NodeDeathPolicy onNodeDeath,
        IReadOnlyList<(Guid Id, DateTimeOffset ScheduledAt)> occurrences,
        CancellationToken cancellationToken
    )
    {
        await using var connection = fixture.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        foreach (var (id, scheduledAt) in occurrences)
        {
            await using var command = _CreateCronOccurrenceInsert(
                fixture,
                connection,
                id,
                cronJobId,
                (int)JobStatus.Idle,
                ownerId: null,
                onNodeDeath,
                lockedUntil: null,
                scheduledAt,
                skippedReason: null,
                CronOccurrenceDisposition.Accounted,
                rawStatus: null,
                createdAtOffsetSeconds: null
            );
            command.Transaction = transaction;

            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    /// <summary>
    /// Stores one copy of the row <paramref name="sourceId" /> for each of <paramref name="scheduledTimes" />, under a new
    /// id and with every other column as stored. For a test that needs thousands of rows only as volume, where the store
    /// copies a row far cheaper than the change tracker sends every column of every row.
    /// </summary>
    public static async Task CopyRowAsync<TEntity>(
        this IJobsCoordinationFixture fixture,
        Guid sourceId,
        IEnumerable<DateTimeOffset> scheduledTimes,
        CancellationToken cancellationToken
    )
        where TEntity : class
    {
        // Two parameters per copy: 1000 copies stay under SQL Server's 2100 parameters per statement.
        const int copiesPerStatement = 1000;

        var table = JobsTestMapping
            .For(new JobsRelationalTables(fixture.Dialect, HeadlessStorageDefaults.Schema), typeof(TEntity))
            .Table;
        var target = table.Sql;
        var id = fixture.Dialect.Quote(fixture.Dialect.Name("Id"));
        var scheduledAt = fixture.Dialect.Quote(fixture.Dialect.Name("ScheduledAt"));
        var copied = table
            .Columns.Where(column =>
                !string.Equals(column, id, StringComparison.Ordinal)
                && !string.Equals(column, scheduledAt, StringComparison.Ordinal)
            )
            .ToArray();
        copied.Should().HaveCount(table.Columns.Count - 2, "the copy replaces the id and the scheduled time");

        foreach (var batch in scheduledTimes.Chunk(copiesPerStatement))
        {
            var seedRows = fixture.SeedRowsSql(
                string.Join(", ", batch.Select((_, index) => $"(@id{index}, @due{index})"))
            );
            var stored = await fixture.ExecuteSqlAsync(
                $"INSERT INTO {target} ({id}, {scheduledAt}, {string.Join(", ", copied)}) "
                    + $"SELECT seed.new_id, seed.due, {string.Join(", ", copied.Select(column => "origin." + column))} "
                    + $"FROM {target} AS origin CROSS JOIN {seedRows} WHERE origin.{id} = @sourceId;",
                cancellationToken,
                [
                    ("@sourceId", sourceId),
                    .. batch.SelectMany(
                        (due, index) =>
                            new (string Name, object? Value)[]
                            {
                                ($"@id{index}", Guid.NewGuid()),
                                ($"@due{index}", fixture.InstantParameter(due)),
                            }
                    ),
                ]
            );
            stored.Should().Be(batch.Length);
        }
    }

    private static DbCommand _CreateCronOccurrenceInsert(
        IJobsCoordinationFixture fixture,
        DbConnection connection,
        Guid id,
        Guid cronJobId,
        int status,
        string? ownerId,
        NodeDeathPolicy onNodeDeath,
        DateTimeOffset? lockedUntil,
        DateTimeOffset scheduledAt,
        string? skippedReason,
        CronOccurrenceDisposition disposition,
        string? rawStatus,
        int? createdAtOffsetSeconds
    )
    {
        var command = connection.CreateCommand();
        var createdAtSql = createdAtOffsetSeconds is { } offset
            ? fixture.UtcNowOffsetSqlExpression(offset)
            : fixture.UtcNowSqlExpression;
        // ScheduledAt is an explicit parameter, not now(): the (CronJobId, ScheduledAt) unique index requires
        // distinct scheduled times when several occurrences of the same cron are seeded together.
        command.CommandText = fixture.Sql(
            $"INSERT INTO {fixture.QualifiedCronJobOccurrencesTable} ({_CronOccurrenceInsertColumns}, "
                + "\"SkippedReason\", \"Disposition\", \"Function\", \"ContractVersion\", \"Request\") "
                + "SELECT @id, @cronJobId, @status, @scheduledAt, "
                + $"{createdAtSql}, {createdAtSql}, 0, 0, @onNodeDeath, {_LeaseValues}, "
                + $"@skippedReason, @disposition, \"Function\", \"ContractVersion\", \"Request\" FROM {fixture.QualifiedCronJobsTable} WHERE \"Id\" = @cronJobId;"
        );

        AddParameter(command, "@id", fixture.ParameterValue(id));
        AddParameter(command, "@cronJobId", fixture.ParameterValue(cronJobId));
        AddParameter(command, "@status", fixture.ParameterValue(rawStatus ?? ((JobStatus)status).ToString()));
        AddParameter(command, "@scheduledAt", fixture.ParameterValue(fixture.InstantParameter(scheduledAt)));
        AddParameter(command, "@onNodeDeath", fixture.ParameterValue(onNodeDeath.ToString()));
        _AddLeaseParameters(fixture, command, SeedLease((JobStatus)status, ownerId, lockedUntil));
        AddParameter(command, "@skippedReason", fixture.ParameterValue((object?)skippedReason ?? DBNull.Value));
        AddParameter(command, "@disposition", fixture.ParameterValue(disposition.ToString()));

        return command;
    }

    /// <summary>Reads back a CronJobOccurrence's raw status string and typed disposition for assertions.</summary>
    public static Task<(string Status, string Disposition)> ReadCronOccurrenceDispositionAsync(
        this IJobsCoordinationFixture fixture,
        Guid id,
        CancellationToken cancellationToken
    ) =>
        fixture.QuerySingleRowAsync(
            $"SELECT \"Status\", \"Disposition\" FROM {fixture.QualifiedCronJobOccurrencesTable} WHERE \"Id\" = @id;",
            static (reader, _) => Task.FromResult((reader.GetString(0), reader.GetString(1))),
            "the seeded cron occurrence must exist",
            cancellationToken,
            ("@id", id)
        );

    /// <summary>
    /// Reads back a CronJobOccurrence's status and the holder of its lease while the lease is Active, for asserting
    /// who holds the row. An ended lease keeps its holder as a record, so the holder alone no longer says the row is
    /// held; read <see cref="ReadCronOccurrenceClaimAsync"/> to assert on the ended lease itself.
    /// </summary>
    public static async Task<(int Status, string? ActiveHolder)> ReadCronOccurrenceAsync(
        this IJobsCoordinationFixture fixture,
        Guid id,
        CancellationToken cancellationToken
    )
    {
        var (status, lease) = await fixture._ReadRowAsync(
            fixture.QualifiedCronJobOccurrencesTable,
            id,
            cancellationToken
        );

        return (status, ActiveHolder(lease));
    }

    /// <summary>Reads a CronJobOccurrence's lease.</summary>
    public static async Task<RowLeaseSnapshot> ReadCronOccurrenceClaimAsync(
        this IJobsCoordinationFixture fixture,
        Guid id,
        CancellationToken cancellationToken
    )
    {
        var (_, lease) = await fixture._ReadRowAsync(fixture.QualifiedCronJobOccurrencesTable, id, cancellationToken);

        return lease;
    }

    /// <summary>Reads a CronJobOccurrence's lease deadline and database-stamped <c>UpdatedAt</c>.</summary>
    public static Task<(DateTimeOffset? ExpiresAt, DateTimeOffset UpdatedAt)> ReadCronOccurrenceClaimTimestampsAsync(
        this IJobsCoordinationFixture fixture,
        Guid id,
        CancellationToken cancellationToken
    ) => fixture._ReadClaimTimestampsAsync(fixture.QualifiedCronJobOccurrencesTable, id, cancellationToken);

    /// <summary>
    /// Reads back a TimeJob's status and the holder of its lease while the lease is Active (see
    /// <see cref="ReadCronOccurrenceAsync"/>).
    /// </summary>
    public static async Task<(int Status, string? ActiveHolder)> ReadTimeJobAsync(
        this IJobsCoordinationFixture fixture,
        Guid id,
        CancellationToken cancellationToken
    )
    {
        var (status, lease, _, _) = await fixture.ReadTimeJobDetailAsync(id, cancellationToken);
        return (status, ActiveHolder(lease));
    }

    /// <summary>
    /// Reads a TimeJob's status, lease, and failure/skip reasons — for asserting dead-node sweep hygiene (terminal
    /// rows end the lease but keep its holder; MarkFailed sets <c>ExceptionMessage</c>, Skip sets
    /// <c>SkippedReason</c>).
    /// </summary>
    public static Task<(
        int Status,
        RowLeaseSnapshot Lease,
        string? ExceptionMessage,
        string? SkippedReason
    )> ReadTimeJobDetailAsync(this IJobsCoordinationFixture fixture, Guid id, CancellationToken cancellationToken) =>
        fixture.QuerySingleRowAsync(
            $"SELECT \"Status\", {LeaseColumnList}, \"ExceptionMessage\", \"SkippedReason\" "
                + $"FROM {fixture.QualifiedTimeJobsTable} WHERE \"Id\" = @id;",
            static async (reader, ct) =>
            {
                // Status persists as its enum name; parse back to the ordinal the callers assert against.
                var status = (int)Enum.Parse<JobStatus>(reader.GetString(0));
                var lease = await ReadLeaseAsync(reader, 1, ct);
                var exceptionMessage = await reader.IsDBNullAsync(6, ct) ? null : reader.GetString(6);
                var skippedReason = await reader.IsDBNullAsync(7, ct) ? null : reader.GetString(7);
                return (status, lease, exceptionMessage, skippedReason);
            },
            $"TimeJob {id} not found.",
            cancellationToken,
            ("@id", id)
        );

    /// <summary>Reads a TimeJob's persisted RetryCount — for asserting crash-durable budget consumption.</summary>
    public static async Task<int> ReadTimeJobRetryCountAsync(
        this IJobsCoordinationFixture fixture,
        Guid id,
        CancellationToken cancellationToken
    )
    {
        var result = await _ExecuteScalarRawAsync(
            fixture,
            fixture.Sql($"SELECT \"RetryCount\" FROM {fixture.QualifiedTimeJobsTable} WHERE \"Id\" = @id;"),
            cancellationToken,
            ("@id", id)
        ) ?? throw new InvalidOperationException($"TimeJob {id} not found.");
        return Convert.ToInt32(result, CultureInfo.InvariantCulture);
    }

    /// <summary>Reads a TimeJob's lease deadline and database-stamped <c>UpdatedAt</c>.</summary>
    public static Task<(DateTimeOffset? ExpiresAt, DateTimeOffset UpdatedAt)> ReadTimeJobClaimTimestampsAsync(
        this IJobsCoordinationFixture fixture,
        Guid id,
        CancellationToken cancellationToken
    ) => fixture._ReadClaimTimestampsAsync(fixture.QualifiedTimeJobsTable, id, cancellationToken);

    /// <summary>The holder of <paramref name="lease"/> while it is Active, else <see langword="null"/>.</summary>
    public static string? ActiveHolder(RowLeaseSnapshot lease) =>
        lease.State == RowLeaseState.Active ? lease.Holder : null;

    /// <summary>
    /// Overwrites a row's lease columns, so a scenario can stage a takeover (a peer at a later generation) or a lapsed
    /// lease without going through a claim.
    /// </summary>
    public static async Task OverwriteLeaseAsync(
        this IJobsCoordinationFixture fixture,
        string table,
        Guid id,
        RowLeaseSnapshot lease,
        CancellationToken cancellationToken
    )
    {
        var affected = await fixture.ExecuteSqlAsync(
            $"UPDATE {table} SET \"LeaseGeneration\" = @leaseGeneration, \"LeaseState\" = @leaseState, "
                + "\"LeaseExpiresAt\" = @leaseExpiresAt, \"LeaseHolder\" = @leaseHolder, "
                + "\"LeaseTakeoverCount\" = @leaseTakeoverCount WHERE \"Id\" = @id;",
            cancellationToken,
            [.. _LeaseParameters(lease), ("@id", id)]
        );
        affected.Should().Be(1, $"row {id} exists in {table}");
    }

    /// <summary>
    /// The lease a seeded row starts with. An owner with a deadline holds the row Active at generation 1. An owner
    /// without one stood for a row whose lease had lapsed: an in-flight or Idle row is seeded Active with an expiry
    /// far in the past, so the sweeps and claims still see a held-but-dead lease, and a terminal row is seeded
    /// Settled, keeping its holder as the record. No owner seeds a never-granted lease.
    /// </summary>
    public static RowLeaseSnapshot SeedLease(JobStatus status, string? ownerId, DateTimeOffset? lockedUntil)
    {
        if (ownerId is null)
        {
            return lockedUntil is { } deadline
                ? new RowLeaseSnapshot(0, RowLeaseState.Idle, deadline, null, 0)
                : default;
        }

        if (lockedUntil is { } until)
        {
            return new RowLeaseSnapshot(1, RowLeaseState.Active, until, ownerId, 0);
        }

        return status is JobStatus.Idle or JobStatus.Queued or JobStatus.InProgress
            ? new RowLeaseSnapshot(1, RowLeaseState.Active, _LapsedLeaseExpiry, ownerId, 0)
            : new RowLeaseSnapshot(1, RowLeaseState.Settled, null, ownerId, 0);
    }

    private static readonly DateTimeOffset _LapsedLeaseExpiry = new(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static Task<(int Status, RowLeaseSnapshot Lease)> _ReadRowAsync(
        this IJobsCoordinationFixture fixture,
        string table,
        Guid id,
        CancellationToken cancellationToken
    ) =>
        fixture.QuerySingleRowAsync(
            $"SELECT \"Status\", {LeaseColumnList} FROM {table} WHERE \"Id\" = @id;",
            static async (reader, ct) =>
                ((int)Enum.Parse<JobStatus>(reader.GetString(0)), await ReadLeaseAsync(reader, 1, ct)),
            $"Row {id} not found in {table}.",
            cancellationToken,
            ("@id", id)
        );

    private static Task<(DateTimeOffset? ExpiresAt, DateTimeOffset UpdatedAt)> _ReadClaimTimestampsAsync(
        this IJobsCoordinationFixture fixture,
        string table,
        Guid id,
        CancellationToken cancellationToken
    ) =>
        fixture.QuerySingleRowAsync(
            $"SELECT \"LeaseExpiresAt\", \"UpdatedAt\" FROM {table} WHERE \"Id\" = @id;",
            static async (reader, ct) =>
            {
                var expiresAt = await reader.IsDBNullAsync(0, ct)
                    ? (DateTimeOffset?)null
                    : await _ReadUtcInstantAsync(reader, 0, ct);
                var updatedAt = await _ReadUtcInstantAsync(reader, 1, ct);
                return (expiresAt, updatedAt);
            },
            $"Row {id} not found in {table}.",
            cancellationToken,
            ("@id", id)
        );

    private static async Task<DateTimeOffset> _ReadUtcInstantAsync(
        DbDataReader reader,
        int ordinal,
        CancellationToken cancellationToken
    ) =>
        await reader.GetFieldValueAsync<object>(ordinal, cancellationToken) switch
        {
            DateTimeOffset instant => instant.ToUniversalTime(),
            DateTime instant => new DateTimeOffset(DateTime.SpecifyKind(instant, DateTimeKind.Utc), TimeSpan.Zero),
            // SQLite keeps UpdatedAt as UTC text without an offset; a raw parse without AssumeUniversal reads it in the host's zone.
            string instant => DateTimeOffset.Parse(
                instant,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal
            ),
            var value => throw new InvalidOperationException(
                $"Column ordinal {ordinal} returned unexpected timestamp value '{value}' ({value?.GetType().FullName})."
            ),
        };

    /// <summary>Reads the five lease columns, in <see cref="LeaseColumnList"/> order, starting at <paramref name="ordinal"/>.</summary>
    internal static async Task<RowLeaseSnapshot> ReadLeaseAsync(
        DbDataReader reader,
        int ordinal,
        CancellationToken cancellationToken
    )
    {
        var generation = Convert.ToInt64(reader.GetValue(ordinal), CultureInfo.InvariantCulture);
        var state = (RowLeaseState)Convert.ToInt16(reader.GetValue(ordinal + 1), CultureInfo.InvariantCulture);
        var expiresAt = await reader.IsDBNullAsync(ordinal + 2, cancellationToken)
            ? (DateTimeOffset?)null
            : await reader.GetFieldValueAsync<DateTimeOffset>(ordinal + 2, cancellationToken);
        var holder = await reader.IsDBNullAsync(ordinal + 3, cancellationToken) ? null : reader.GetString(ordinal + 3);
        var takeovers = Convert.ToInt32(reader.GetValue(ordinal + 4), CultureInfo.InvariantCulture);

        return new RowLeaseSnapshot(generation, state, expiresAt, holder, takeovers);
    }

    private static (string Name, object? Value)[] _LeaseParameters(RowLeaseSnapshot lease) =>
        [
            ("@leaseGeneration", lease.Generation),
            ("@leaseState", (short)lease.State),
            ("@leaseExpiresAt", lease.ExpiresAt),
            ("@leaseHolder", lease.Holder),
            ("@leaseTakeoverCount", lease.TakeoverCount),
        ];

    private static void _AddLeaseParameters(IJobsCoordinationFixture fixture, DbCommand command, RowLeaseSnapshot lease)
    {
        foreach (var (name, value) in _LeaseParameters(lease))
        {
            AddParameter(command, name, fixture.ParameterValue(value));
        }
    }

    /// <summary>Reads a TimeJob's persisted <c>TenantId</c> (system scope reads back as <see langword="null"/>).</summary>
    public static async Task<string?> ReadTimeJobTenantAsync(
        this IJobsCoordinationFixture fixture,
        Guid id,
        CancellationToken cancellationToken
    )
    {
        var scalar = await _ExecuteScalarRawAsync(
            fixture,
            fixture.Sql($"SELECT \"TenantId\" FROM {fixture.QualifiedTimeJobsTable} WHERE \"Id\" = @id;"),
            cancellationToken,
            ("@id", id)
        );

        return scalar is null or DBNull ? null : (string)scalar;
    }

    // Column identifiers are double-quoted: SQL Server accepts ANSI double quotes for delimited identifiers
    // (QUOTED_IDENTIFIER is ON by default for SqlClient). Statements pass through Sql(), which converts them to the
    // snake_case columns on Postgres.
    // The lease columns, in the order ReadLeaseAsync reads and _LeaseValues binds them.
    internal const string LeaseColumnList =
        "\"LeaseGeneration\", \"LeaseState\", \"LeaseExpiresAt\", \"LeaseHolder\", \"LeaseTakeoverCount\"";

    private const string _LeaseValues =
        "@leaseGeneration, @leaseState, @leaseExpiresAt, @leaseHolder, @leaseTakeoverCount";

    private const string _InsertColumns =
        "\"Id\", \"Function\", \"Description\", \"Status\", "
        + "\"CreatedAt\", \"UpdatedAt\", \"ElapsedMilliseconds\", \"Retries\", \"RetryCount\", \"OnNodeDeath\", "
        + LeaseColumnList;

    private const string _CronInsertColumns =
        "\"Id\", \"Function\", \"Description\", \"Expression\", \"TimeZoneId\", \"IsPaused\", \"ScheduleRevision\", "
        + "\"Retries\", \"CreatedAt\", \"UpdatedAt\", \"OnNodeDeath\", "
        + "\"ReconciledThrough\", \"NextDueAt\", \"MissedRunGraceSeconds\", \"OnMissedRun\"";

    private const string _CronOccurrenceInsertColumns =
        "\"Id\", \"CronJobId\", \"Status\", \"ScheduledAt\", "
        + "\"CreatedAt\", \"UpdatedAt\", \"ElapsedMilliseconds\", \"RetryCount\", \"OnNodeDeath\", "
        + LeaseColumnList;

    // Both Npgsql and SqlClient accept the "@name" parameter form. Internal so the chain-conformance tests reuse it.
    internal static void AddParameter(DbCommand command, string name, object? value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value ?? DBNull.Value;
        command.Parameters.Add(parameter);
    }
}

/// <summary>
/// Wraps a built (and optionally started) test <see cref="IHost" />, stopping and disposing it automatically on
/// <see cref="DisposeAsync" /> so scenarios never need manual <c>try / finally { await host.StopAsync(...); }</c>
/// boilerplate.
/// </summary>
public sealed class StartedJobsHost(IHost host, bool started = true) : IAsyncDisposable
{
    private bool _stopped = !started;
    private bool _disposed;

    public IHost Host { get; } = host;

    public IServiceProvider Services => Host.Services;

    public IJobPersistenceProvider Persistence => Services.GetRequiredService<IJobPersistenceProvider>();

    public ITimeJobManager TimeJobs => Services.GetRequiredService<ITimeJobManager>();

    public ICronJobManager CronJobs => Services.GetRequiredService<ICronJobManager>();

    public IJobScheduler Scheduler => Services.GetRequiredService<IJobScheduler>();

    public INodeMembership Membership => Services.GetRequiredService<INodeMembership>();

    public string OwnerTag => Membership.GetOwnerTag()!;

    /// <summary>
    /// A new, unopened connection from the store's own source, so a hook on the host's statements and commits also sees
    /// what runs on it.
    /// </summary>
    internal DbConnection CreateStoreConnection() =>
        Services.GetRequiredService<RelationalJobsStorage>().CreateConnection();

    internal void MarkStarted() => _stopped = false;

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (_stopped)
        {
            return;
        }

        _stopped = true;
        await Host.StopAsync(cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        try
        {
            if (!_stopped)
            {
                _stopped = true;
                await Host.StopAsync(CancellationToken.None).ConfigureAwait(false);
            }
        }
        finally
        {
            Host.Dispose();
        }
    }
}

/// <summary>
/// Stable owner with never-lost membership, so scenarios can claim directly without relying on a
/// coordination-backed live membership.
/// </summary>
internal sealed class HarnessFixedOwnerIdentity(string owner) : IJobsOwnerIdentity
{
    public string DisplayOwner => owner;

    public bool TryGetStampOwner([NotNullWhen(true)] out string? stampOwner)
    {
        stampOwner = owner;
        return true;
    }

    public CancellationToken MembershipLostToken => CancellationToken.None;

    public CancellationToken GetMembershipLostToken(string? claimOwner) => MembershipLostToken;

    public ValueTask<bool> WaitForMembershipAsync(CancellationToken cancellationToken) => ValueTask.FromResult(false);
}

/// <summary>Typed payload registered as a generated-equivalent job-function request by the relational harness.</summary>
public sealed record CoordinatedFacadeRequest(Guid Id, string Value);

/// <summary>
/// The class the plain coordinated registration names, so scheduling code can address that job without arguments by
/// its type.
/// </summary>
public sealed class CoordinatedJob : IJob
{
    public ValueTask<Result> ExecuteAsync(JobContext context, CancellationToken cancellationToken) =>
        ValueTask.FromResult(Result.Success);
}

internal static class CoordinatedEnqueueJobs
{
#pragma warning disable IDE0060 // These methods are registered as job-function delegates, whose context and token are part of the required signature.
    public static Task RunAsync(JobContext context, CancellationToken cancellationToken) => Task.CompletedTask;

    public static Task RunAsync(JobContext<CoordinatedFacadeRequest> context, CancellationToken cancellationToken) =>
        Task.CompletedTask;
#pragma warning restore IDE0060
}

public sealed class JobsScheduleMiddlewareProbe
{
    public int Calls { get; private set; }

    public void Record() => Calls++;
}

/// <summary>
/// The hand-written equivalent of the jobs in a generated module for the relational conformance suite. Every harness host
/// adds it, because each host builds its own job catalog, and sets a host default failure policy, because these jobs state
/// none so that the policy suites can exercise the default.
/// </summary>
public sealed class CoordinatedJobsModule : IJobsModule
{
    private CoordinatedJobsModule() { }

    static void IJobsModule.Register(JobsCatalogBuilder catalog)
    {
        catalog.AddScheduleMiddleware(
            "Tests:CoordinatedScheduleProbe",
            JobsCoordinationFixtureExtensions.CoordinatedFunctionName,
            JobMiddlewarePriority.Default,
            static (context, next, cancellationToken) =>
            {
                context.Services.GetService<JobsScheduleMiddlewareProbe>()?.Record();
                return next(cancellationToken);
            }
        );
        static JobFunctionRegistration registration(JobFunctionDelegate run, Type? jobType = null) =>
            new()
            {
                CronExpression = string.Empty,
                Priority = JobPriority.LongRunning,
                Delegate = run,
                MaxConcurrency = 1,
                JobType = jobType,
            };

        static JobFunctionDescriptor descriptor(string name, Type? requestType = null) =>
            new(name, requestType, string.Empty, JobPriority.LongRunning, 1);

        catalog.AddFunctions(
            new Dictionary<string, JobFunctionRegistration>(StringComparer.Ordinal)
            {
                [JobsCoordinationFixtureExtensions.CoordinatedFunctionName] = registration(
                    static async (_, context, cancellationToken) =>
                    {
                        await CoordinatedEnqueueJobs.RunAsync(context, cancellationToken);

                        return Result.Success;
                    },
                    typeof(CoordinatedJob)
                ),
                [JobsCoordinationFixtureExtensions.CoordinatedProgressFunctionName] = registration(
                    static async (_, context, cancellationToken) =>
                    {
                        // Far faster than the progress interval, so the throttle has to coalesce almost every report.
                        for (var report = 1; report <= JobsCoordinationFixtureExtensions.ProgressReports; report++)
                        {
                            context.ReportProgress(
                                100d * report / JobsCoordinationFixtureExtensions.ProgressReports,
                                string.Create(CultureInfo.InvariantCulture, $"report {report}")
                            );
                            // real-wait: the reports must arrive spread over real time, because the throttle under test is the progress writer's interval wait on the host's system clock; back to back, a writer with no throttle would also finish with one write and the test could not tell
                            await Task.Delay(1, cancellationToken).ConfigureAwait(false);
                        }

                        return Result.Success;
                    }
                ),
                [JobsCoordinationFixtureExtensions.CoordinatedFacadeFunctionName] = registration(
                    static async (_, context, cancellationToken) =>
                    {
                        var request = await JobsRequestProvider
                            .GetRequestAsync<CoordinatedFacadeRequest>(context, cancellationToken)
                            .ConfigureAwait(false);
                        await CoordinatedEnqueueJobs
                            .RunAsync(new JobContext<CoordinatedFacadeRequest>(context, request), cancellationToken)
                            .ConfigureAwait(false);

                        return Result.Success;
                    }
                ),
            }
        );
        catalog.AddRequestTypes(
            new Dictionary<string, (string, Type)>(StringComparer.Ordinal)
            {
                [JobsCoordinationFixtureExtensions.CoordinatedFacadeFunctionName] = (
                    typeof(CoordinatedFacadeRequest).FullName!,
                    typeof(CoordinatedFacadeRequest)
                ),
            }
        );
        catalog.AddDescriptors(
            new Dictionary<string, JobFunctionDescriptor>(StringComparer.Ordinal)
            {
                [JobsCoordinationFixtureExtensions.CoordinatedFunctionName] = descriptor(
                    JobsCoordinationFixtureExtensions.CoordinatedFunctionName
                ),
                [JobsCoordinationFixtureExtensions.CoordinatedProgressFunctionName] = descriptor(
                    JobsCoordinationFixtureExtensions.CoordinatedProgressFunctionName
                ),
                [JobsCoordinationFixtureExtensions.CoordinatedFacadeFunctionName] = descriptor(
                    JobsCoordinationFixtureExtensions.CoordinatedFacadeFunctionName,
                    typeof(CoordinatedFacadeRequest)
                ),
            }
        );
    }
}

/// <summary>
/// Consumer-supplied ambient <see cref="ICurrentTenant" /> for the tenancy conformance host: an AsyncLocal-backed
/// tenant a test drives with <see cref="Change" /> to prove schedule-time ambient capture end-to-end. Being neither
/// the framework <c>CurrentTenant</c> nor <c>NullCurrentTenant</c>, it registers as a real tenant source that satisfies
/// the Jobs propagation startup validator.
/// </summary>
internal sealed class HarnessAmbientCurrentTenant : ICurrentTenant
{
    private readonly AsyncLocal<string?> _current = new();

    public bool IsAvailable => _current.Value is not null;

    public string? Id => _current.Value;

    public string? Name => null;

    public IDisposable Change(string? id, string? name = null)
    {
        var previous = _current.Value;
        _current.Value = id;

        return new TenantScope(() => _current.Value = previous);
    }

    private sealed class TenantScope(Action onDispose) : IDisposable
    {
        public void Dispose() => onDispose();
    }
}

/// <summary>Observes scheduler wake-ups so conformance tests can distinguish pre-commit from post-commit effects.</summary>
public sealed class JobsSideEffectsProbe : IJobsHostScheduler, IJobsNotificationHubSender
{
    private readonly ConcurrentQueue<Guid> _notificationIds = new();
    private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _restartCount;

    bool IJobsHostScheduler.IsRunning => false;

    public int RestartCount => Volatile.Read(ref _restartCount);

    public Guid[] NotificationIds => [.. _notificationIds];

    /// <summary>
    /// Waits until the post-commit worker has delivered at least <paramref name="restarts" /> scheduler wake-ups and
    /// <paramref name="notifications" /> notifications. A commit only enqueues its signal; the worker delivers it
    /// asynchronously, so reading the counts right after the commit races it.
    /// </summary>
    public async Task WaitForPostCommitSignalsAsync(
        int restarts,
        int notifications,
        CancellationToken cancellationToken
    )
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));

        try
        {
            while (true)
            {
                // Taken before the check, so a delivery that lands between the check and the wait still wakes it.
                var changed = Volatile.Read(ref _changed).Task;

                if (RestartCount >= restarts && _notificationIds.Count >= notifications)
                {
                    return;
                }

                await changed.WaitAsync(timeout.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Fall through: the caller's assertions then report the counts that did arrive.
        }
    }

    Task IJobsHostScheduler.StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    Task IJobsHostScheduler.StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    void IJobsHostScheduler.RestartIfNeeded(DateTimeOffset? dateTime)
    {
        if (dateTime is not null)
        {
            Interlocked.Increment(ref _restartCount);
            _NotifyChanged();
        }
    }

    void IJobsHostScheduler.Restart()
    {
        Interlocked.Increment(ref _restartCount);
        _NotifyChanged();
    }

    Task IJobsNotificationHubSender.AddTimeJobNotifyAsync(Guid id)
    {
        _notificationIds.Enqueue(id);
        _NotifyChanged();
        return Task.CompletedTask;
    }

    // Wakes every waiter and arms the next round; a waiter that arrives later waits for the next delivery.
    private void _NotifyChanged()
    {
        Interlocked
            .Exchange(ref _changed, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously))
            .TrySetResult();
    }

    Task IJobsNotificationHubSender.AddCronJobNotifyAsync(object cronJob) => Task.CompletedTask;

    Task IJobsNotificationHubSender.UpdateCronJobNotifyAsync(object cronJob) => Task.CompletedTask;

    Task IJobsNotificationHubSender.RemoveCronJobNotifyAsync(Guid id) => Task.CompletedTask;

    Task IJobsNotificationHubSender.AddTimeJobsBatchNotifyAsync() => Task.CompletedTask;

    Task IJobsNotificationHubSender.UpdateTimeJobNotifyAsync(object timeJob) => Task.CompletedTask;

    Task IJobsNotificationHubSender.RemoveTimeJobNotifyAsync(Guid id) => Task.CompletedTask;

    void IJobsNotificationHubSender.UpdateActiveThreads(object activeThreads) { }

    void IJobsNotificationHubSender.UpdateNextOccurrence(object nextOccurrence) { }

    void IJobsNotificationHubSender.UpdateHostStatus(object active) { }

    void IJobsNotificationHubSender.UpdateHostException(object exceptionMessage) { }

    Task IJobsNotificationHubSender.AddCronOccurrenceAsync(Guid groupId, object occurrence) => Task.CompletedTask;

    Task IJobsNotificationHubSender.UpdateCronOccurrenceAsync(Guid groupId, object occurrence) => Task.CompletedTask;

    Task IJobsNotificationHubSender.UpdateTimeJobFromExecutionState(JobExecutionState executionState) =>
        Task.CompletedTask;

    Task IJobsNotificationHubSender.UpdateCronOccurrenceFromExecutionState(JobExecutionState executionState) =>
        Task.CompletedTask;

    Task IJobsNotificationHubSender.CanceledJobNotifyAsync(Guid id) => Task.CompletedTask;

    void IJobsNotificationHubSender.UpdateJobProgress(JobExecutionState executionState, JobProgress progress) { }
}

/// <summary>
/// Wraps the live connection/transaction <see cref="IJobsCoordinationFixture.RunCoordinatedTransactionAsync" />
/// hands to a test body as an <see cref="IRelationalUnitOfWorkResource" />, for scenarios that call an
/// <c>ICoordinatedJobWriter</c> directly rather than through a manager resolved from the scope.
/// </summary>
public sealed class FixedRelationalResource(DbConnection connection, DbTransaction transaction)
    : IRelationalUnitOfWorkResource
{
    public DbConnection Connection { get; } = connection;

    public DbTransaction Transaction { get; } = transaction;

    public bool IsOwned => false;

    public bool IsTransactionCompleted => false;

    public ValueTask CommitAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;

    public ValueTask RollbackAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;
}
