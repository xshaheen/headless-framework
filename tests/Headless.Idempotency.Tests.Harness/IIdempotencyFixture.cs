// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless.Hosting;
using Headless.Idempotency;
using Headless.MultiTenancy;
using Headless.UnitOfWork;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Tests;

/// <summary>
/// What a provider leaf supplies to run <see cref="IdempotencyConformanceTests{TFixture}" />: the idempotency
/// registration against one database, raw connections to it, the provider's raw-ADO unit entry point, and direct
/// access to the stored record rows.
/// </summary>
public interface IIdempotencyFixture
{
    /// <summary>Chooses the idempotency provider under test, pointed at the shared database.</summary>
    void ConfigureIdempotency(HeadlessIdempotencySetupBuilder setup);

    /// <summary>
    /// Whether the provider's units run on a database connection. A provider without a database (in memory) returns
    /// <see langword="false" />: the suite then begins its units resource-less, and the leaf omits the scenarios that
    /// need a connection or a database clock frozen at transaction start.
    /// </summary>
    bool RunsUnitsOnConnections => true;

    /// <summary>
    /// Whether the provider admits a key inside a caller's unit. SQLite refuses: it has no counter that survives the
    /// caller's rollback, so a rolled-back admission's generation could be issued again. The suite then skips the
    /// enlisted-admission scenarios, and the oracle expects the refusal instead of the model's admission.
    /// </summary>
    bool SupportsEnlistedAdmission => true;

    /// <summary>
    /// Whether the provider counts takeovers. The cache provider does not, so its inspection reports a
    /// <see langword="null" /> takeover count.
    /// </summary>
    bool StoresTakeoverCount => true;

    /// <summary>
    /// Whether the provider's purge deletes records. The cache provider's entries expire in the cache, so it describes
    /// no purge schedule.
    /// </summary>
    bool PurgeDeletesRecords => true;

    /// <summary>Creates an unopened connection to the shared database.</summary>
    DbConnection CreateConnection();

    /// <summary>
    /// Runs <paramref name="operation"/> in an owned unit on <paramref name="connection"/>, through <c>RunAsync</c>.
    /// </summary>
    Task RunOwnedAsync(
        IUnitOfWorkFactory factory,
        DbConnection connection,
        Func<IUnitOfWork, Task> operation,
        CancellationToken cancellationToken
    );

    /// <summary>Begins an owned unit on <paramref name="connection" /> through the provider's raw-ADO entry point.</summary>
    ValueTask<IUnitOfWork> BeginOwnedAsync(
        IUnitOfWorkFactory factory,
        DbConnection connection,
        CancellationToken cancellationToken
    );

    /// <summary>
    /// Reads the committed record of <paramref name="key" /> on an independent connection, or <see langword="null" />
    /// when it has no row. The suite calls it only while no unit holds the row.
    /// </summary>
    Task<StoredRecord?> ReadRecordAsync(IdempotencyRecordKey key, CancellationToken cancellationToken);

    /// <summary>
    /// Moves the record's <c>retention_until</c> back by <paramref name="by" /> on an independent connection, so a test
    /// can let time pass without waiting.
    /// </summary>
    Task ShiftRecordIntoPastAsync(IdempotencyRecordKey key, TimeSpan by, CancellationToken cancellationToken);

    /// <summary>
    /// Moves the record's <c>lease_expires_at</c> back by <paramref name="by" /> on an independent connection, so a test
    /// can let an admitted attempt's lease expire without waiting.
    /// </summary>
    Task ShiftLeaseIntoPastAsync(IdempotencyRecordKey key, TimeSpan by, CancellationToken cancellationToken);

    /// <summary>Runs a trivial statement inside <paramref name="unit" />'s transaction, so the transaction has begun.</summary>
    Task TouchAsync(IUnitOfWork unit, CancellationToken cancellationToken);
}

/// <summary>One stored idempotency record row.</summary>
public sealed record StoredRecord(
    IdempotencyRecordStatus Status,
    string FingerprintAlgorithm,
    byte[] Fingerprint,
    long? Generation,
    DateTimeOffset? LeaseExpiresAt,
    byte[]? Result,
    string? ResultContract,
    DateTimeOffset RetentionUntil,
    string? RecoveryPoint,
    byte[]? RecoveryState,
    string? RecoveryContract
);

public static class IdempotencyFixtureExtensions
{
    /// <summary>
    /// How long a call waiting on another transaction's record row must stay blocked. Long enough that a call not
    /// waiting on the row lock would certainly have returned within it.
    /// </summary>
    public static readonly TimeSpan BlockedObservationWindow = TimeSpan.FromMilliseconds(750);

    /// <summary>Upper bound for a blocked call to finish once the holder ends its transaction.</summary>
    public static readonly TimeSpan ReleaseTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Builds an independent host (its own service provider and connection pool) with idempotency on the provider
    /// under test, runs its storage initializer, and returns it. The retention purge is off unless
    /// <paramref name="configure" /> turns it on; the hosted service is never started by this method.
    /// <paramref name="configureServices" /> adds registrations beside idempotency, such as a logger provider a test
    /// observes the product through.
    /// </summary>
    public static async ValueTask<IdempotencyHost> CreateHostAsync(
        this IIdempotencyFixture fixture,
        Action<HeadlessIdempotencySetupBuilder>? configure = null,
        Action<IServiceCollection>? configureServices = null,
        CancellationToken cancellationToken = default
    )
    {
        var services = new ServiceCollection();
        services.AddLogging();
        configureServices?.Invoke(services);
        services.AddHeadlessIdempotency(setup =>
        {
            fixture.ConfigureIdempotency(setup);
            setup.ConfigureOptions(options => options.PurgeInterval = null);
            configure?.Invoke(setup);
        });

        // A host start only verifies the schema, so the test host creates it first, as a development host does.
        services.AddDeployStepsOnStartup(o => o.Seed = false);

        var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });

        foreach (var initializer in provider.GetServices<IHostedService>().OfType<IHostedLifecycleService>())
        {
            await initializer.StartingAsync(cancellationToken).ConfigureAwait(false);
        }

        return new IdempotencyHost(provider);
    }

    /// <summary>Runs <paramref name="operation"/> in an owned unit on a new connection, through <c>RunAsync</c>.</summary>
    public static async ValueTask RunUnitAsync(
        this IIdempotencyFixture fixture,
        IdempotencyHost host,
        Func<IUnitOfWork, Task> operation,
        CancellationToken cancellationToken = default
    )
    {
        if (!fixture.RunsUnitsOnConnections)
        {
            await host.Factory.RunAsync((unit, _) => operation(unit), cancellationToken).ConfigureAwait(false);

            return;
        }

        await using var connection = fixture.CreateConnection();
        await fixture.RunOwnedAsync(host.Factory, connection, operation, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Begins an owned unit on a new connection to the shared database, or a resource-less unit when the provider runs
    /// its units on no connection.
    /// </summary>
    public static async ValueTask<IdempotencyUnit> BeginUnitAsync(
        this IIdempotencyFixture fixture,
        IdempotencyHost host,
        CancellationToken cancellationToken = default
    )
    {
        if (!fixture.RunsUnitsOnConnections)
        {
            var resourceLess = await host
                .Factory.BeginAsync(cancellationToken: cancellationToken)
                .ConfigureAwait(false);

            return new IdempotencyUnit(resourceLess, connection: null);
        }

        var connection = fixture.CreateConnection();

        try
        {
            var unit = await fixture.BeginOwnedAsync(host.Factory, connection, cancellationToken).ConfigureAwait(false);

            return new IdempotencyUnit(unit, connection);
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);

            throw;
        }
    }
}

/// <summary>One independently built host: its own service provider, options, and connection pool.</summary>
public sealed class IdempotencyHost(ServiceProvider services) : IAsyncDisposable
{
    public IServiceProvider Services => services;

    public IIdempotentOperations Operations { get; } = services.GetRequiredService<IIdempotentOperations>();

    public IIdempotencyInspector Inspector { get; } = services.GetRequiredService<IIdempotencyInspector>();

    public IIdempotencyRecordStore Store { get; } = services.GetRequiredService<IIdempotencyRecordStore>();

    public IUnitOfWorkFactory Factory { get; } = services.GetRequiredService<IUnitOfWorkFactory>();

    public ICurrentTenant CurrentTenant { get; } = services.GetRequiredService<ICurrentTenant>();

    /// <summary>The registered retention purge service, not started.</summary>
    public IHostedService RetentionService { get; } =
        services
            .GetServices<IHostedService>()
            .Single(static s =>
                string.Equals(s.GetType().Name, "IdempotencyRetentionService", StringComparison.Ordinal)
            );

    public ValueTask DisposeAsync()
    {
        return services.DisposeAsync();
    }
}

/// <summary>An owned unit of work over a raw connection, or a resource-less one, disposing the connection with it.</summary>
public sealed class IdempotencyUnit(IUnitOfWork unit, DbConnection? connection) : IAsyncDisposable
{
    public IUnitOfWork Unit { get; } = unit;

    public async Task CommitAsync(CancellationToken cancellationToken = default)
    {
        await Unit.CompleteAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task RollbackAsync()
    {
        await Unit.RollbackAsync().ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        await Unit.DisposeAsync().ConfigureAwait(false);

        if (connection is not null)
        {
            await connection.DisposeAsync().ConfigureAwait(false);
        }
    }
}
