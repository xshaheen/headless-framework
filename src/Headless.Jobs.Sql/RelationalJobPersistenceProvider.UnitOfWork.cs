// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using Headless.Caching;
using Headless.UnitOfWork;

namespace Headless.Jobs;

/// <summary>
/// Writes that run on a unit of work's own connection and transaction. None of them opens a savepoint, commits, or
/// retries: the caller owns the transaction, and only it can run the whole unit again.
/// </summary>
internal sealed partial class RelationalJobPersistenceProvider
{
    public void ValidateContext(
        IRelationalUnitOfWorkResource relationalResource,
        CoordinatedContextValidation validation = CoordinatedContextValidation.None
    )
    {
        _ValidateResource(relationalResource);

        if (
            validation is CoordinatedContextValidation.Keyed or CoordinatedContextValidation.Idempotency
            && !storage.Provider.SupportsKeyedAndIdempotency
        )
        {
            throw new NotSupportedException("Coordinated keyed Jobs writes require PostgreSQL or SQL Server.");
        }

        if (validation is CoordinatedContextValidation.Signal && !storage.Provider.SupportsWorkflowSignals)
        {
            throw new NotSupportedException(
                $"The {storage.Provider.ProviderName} Jobs store does not support coordinated workflow signal writes."
            );
        }
    }

    public async Task<TimeJobDueTimeSeedResult> WriteTimeJobsAsync(
        TimeJobEntity[] jobs,
        TimeJobDueTimeSeeder? seeder,
        IRelationalUnitOfWorkResource relationalResource,
        CancellationToken cancellationToken = default
    )
    {
        var (rows, hasParentReferences) = _PrepareOrdinaryInsert(jobs);
        _ValidateResource(relationalResource);
        var session = _runner.Session(relationalResource.Connection, relationalResource.Transaction);

        return await _InsertOrdinaryTimeJobsAsync(session, jobs, rows, hasParentReferences, seeder, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task InvalidateCronExpressionsCacheAsync()
    {
        if (cache is null)
        {
            return;
        }

        try
        {
            // Runs after the cron write committed, so a caller's cancellation must not leave the entry stale.
            await cache.RemoveAsync(_CronCache, _CronExpressionsKey, CancellationToken.None).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // The write already committed; a cache outage only delays readers until the entry expires.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            logger.CronExpressionsCacheInvalidationFailed(exception, _CronCache.GetKey(_CronExpressionsKey));
        }
    }

    private void _ValidateResource(IRelationalUnitOfWorkResource relationalResource)
    {
        var connection = relationalResource.Connection;
        var transaction = relationalResource.Transaction;

        if (
            connection.State != ConnectionState.Open
            || !ReferenceEquals(transaction.Connection, connection)
            || relationalResource.IsTransactionCompleted
        )
        {
            throw new InvalidOperationException(
                "Atomic Jobs enlistment requires the exact live, open caller connection and its active transaction."
            );
        }

        // Never opened: the identity comparison reads only what its connection string names.
        using var configured = storage.CreateConnection();

        if (
            !Dialect.ConnectionType.IsInstanceOfType(connection)
            || !Dialect.TransactionType.IsInstanceOfType(transaction)
            || !RelationalDatabaseIdentity.IsSameDatabase(configured, connection)
        )
        {
            throw new InvalidOperationException(
                "The active unit of work's transaction belongs to another database, so this Jobs operation cannot "
                    + "enlist. Use the same database, or call the injected scheduler or inspector for an autonomous operation."
            );
        }
    }
}
