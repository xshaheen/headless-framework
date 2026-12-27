// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using Headless.UnitOfWork;
using Microsoft.EntityFrameworkCore;

namespace Headless.Jobs.Infrastructure;

internal sealed partial class JobsEfCorePersistenceProvider<TDbContext, TTimeJob, TCronJob>
    where TDbContext : DbContext
    where TTimeJob : TimeJobEntity<TTimeJob>, new()
    where TCronJob : CronJobEntity, new()
{
    void ICoordinatedJobWriter<TTimeJob, TCronJob>.ValidateContext(
        IRelationalUnitOfWorkResource relationalResource,
        CoordinatedContextValidation validation
    ) => _ValidateRelationalResource(relationalResource, validation);

    private void _ValidateRelationalResource(
        IRelationalUnitOfWorkResource relationalResource,
        CoordinatedContextValidation validation = CoordinatedContextValidation.None
    )
    {
        using var context = _CreateCoordinatedContext(relationalResource);
        switch (validation)
        {
            case CoordinatedContextValidation.Keyed:
                _RequireKeyedSavepoints(context);
                JobsKeyedModelConfiguration.ValidateOrdinalScope<TTimeJob>(context);
                break;

            case CoordinatedContextValidation.Idempotency:
                _RequireKeyedSavepoints(context);
                JobsIdempotencyModelConfiguration.ValidateOrdinalScope(context);
                break;

            case CoordinatedContextValidation.Signal:
                _RequireSavepoints(context, "workflow signal write");
                _ValidateSignalModelOrdinalIfSupported(context);
                break;
        }
    }

    private TDbContext _CreateCoordinatedContext(IRelationalUnitOfWorkResource relationalResource)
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

        // Finish OnConfiguring before binding: a same-database override must not replace the borrowed caller handles.
        var context = _CreateContext(new CoordinatedJobsDbContextOptions<TDbContext>(_coordinatedWriteOptions));
        try
        {
            if (!RelationalDatabaseIdentity.IsSameDatabase(context.Database.GetDbConnection(), connection))
            {
                throw new InvalidOperationException(
                    "The active unit of work's transaction belongs to another database, so this Jobs write cannot "
                        + "enlist. Use the same database, or schedule through an injected scheduler for an autonomous write."
                );
            }

            context.Database.SetDbConnection(connection, contextOwnsConnection: false);
            context.Database.UseTransaction(transaction);
            return context;
        }
        catch
        {
            context.Dispose();
            throw;
        }
    }

    private static void _RequireKeyedSavepoints(TDbContext context)
    {
        if (
            context.Database.ProviderName
            is not ("Npgsql.EntityFrameworkCore.PostgreSQL" or "Microsoft.EntityFrameworkCore.SqlServer")
        )
        {
            throw new NotSupportedException("Coordinated keyed Jobs writes require PostgreSQL or SQL Server.");
        }

        _RequireSavepoints(context, "keyed Jobs write");
    }

    private static void _RequireSavepoints(TDbContext context, string operationLabel)
    {
        if (context.Database.CurrentTransaction?.SupportsSavepoints != true)
        {
            throw new NotSupportedException(
                $"The {operationLabel} requires operation savepoints. No write was attempted; use a transaction configuration that supports savepoints."
            );
        }
    }

    async Task<KeyedJobWriteResult> ICoordinatedJobWriter<TTimeJob, TCronJob>.WriteKeyedTimeJobAsync(
        JobKey key,
        TTimeJob job,
        long? expectedGeneration,
        IRelationalUnitOfWorkResource relationalResource,
        CancellationToken cancellationToken
    )
    {
        await using var context = _CreateCoordinatedContext(relationalResource);
        _RequireKeyedSavepoints(context);
        var writeResult = await _WithSavepointAsync(
                context,
                "keyed Jobs operation",
                () => _ScheduleKeyedAsync(context, key, job, expectedGeneration, cancellationToken),
                cancellationToken
            )
            .ConfigureAwait(false);
        return writeResult with { Result = writeResult.Result with { IsProvisional = true } };
    }

    async Task<JobScheduleResult> ICoordinatedJobWriter<TTimeJob, TCronJob>.CancelKeyedTimeJobAsync(
        JobKeyScope scope,
        JobKey key,
        long expectedGeneration,
        IRelationalUnitOfWorkResource relationalResource,
        CancellationToken cancellationToken
    )
    {
        await using var context = _CreateCoordinatedContext(relationalResource);
        _RequireKeyedSavepoints(context);
        var result = await _WithSavepointAsync(
                context,
                "keyed Jobs operation",
                () => _CancelKeyedAsync(context, scope, key, expectedGeneration, cancellationToken),
                cancellationToken
            )
            .ConfigureAwait(false);
        return result with { IsProvisional = true };
    }

    async Task<JobIdempotencyEnqueueResult> ICoordinatedJobWriter<TTimeJob, TCronJob>.WriteIdempotentTimeJobAsync(
        TTimeJob job,
        string idempotencyKey,
        TimeSpan idempotencyTtl,
        TimeJobDueTimeSeeder? seeder,
        IRelationalUnitOfWorkResource relationalResource,
        CancellationToken cancellationToken
    )
    {
        await using var context = _CreateCoordinatedContext(relationalResource);
        _RequireKeyedSavepoints(context);
        var result = await _WithSavepointAsync(
                context,
                "idempotent Jobs enqueue",
                () => _AddIdempotentAsync(context, job, idempotencyKey, idempotencyTtl, seeder, cancellationToken),
                cancellationToken
            )
            .ConfigureAwait(false);
        return result with { IsProvisional = true };
    }

    async Task<JobSignalSendResult> ICoordinatedJobWriter<TTimeJob, TCronJob>.WriteWorkflowSignalAsync(
        JobSignalSendRequest request,
        IRelationalUnitOfWorkResource relationalResource,
        CancellationToken cancellationToken
    )
    {
        _ValidateSignalSendRequest(request);
        await using var context = _CreateCoordinatedContext(relationalResource);
        try
        {
            return await _WithSavepointAsync(
                    context,
                    "workflow signal write",
                    () =>
                        _SendWorkflowSignalCoreAsync(
                            context,
                            request,
                            forceFullSettlementLocks: false,
                            cancellationToken
                        ),
                    cancellationToken
                )
                .ConfigureAwait(false);
        }
        catch (SignalStateChangedRetryException)
        {
            return await _WithSavepointAsync(
                    context,
                    "workflow signal write",
                    () =>
                        _SendWorkflowSignalCoreAsync(
                            context,
                            request,
                            forceFullSettlementLocks: true,
                            cancellationToken
                        ),
                    cancellationToken
                )
                .ConfigureAwait(false);
        }
    }

    private static async Task<TResult> _WithSavepointAsync<TResult>(
        TDbContext context,
        string operationLabel,
        Func<Task<TResult>> operation,
        CancellationToken cancellationToken
    )
    {
        var transaction = context.Database.CurrentTransaction!;
        _RequireSavepoints(context, operationLabel);

        var savepoint = "jobs_" + Guid.NewGuid().ToString("N")[..24];
        // SaveChanges' automatic savepoint starts after any preceding ExecuteUpdate. Protect the entire kernel.
        await transaction.CreateSavepointAsync(savepoint, cancellationToken).ConfigureAwait(false);
        try
        {
            var result = await operation().ConfigureAwait(false);
            await transaction.ReleaseSavepointAsync(savepoint, cancellationToken).ConfigureAwait(false);
            return result;
        }
        catch (Exception failure)
        {
            // Request cancellation must not skip restoration of partially written rows inside the savepoint.
            using var rollbackBudget = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            try
            {
                await transaction.RollbackToSavepointAsync(savepoint, rollbackBudget.Token).ConfigureAwait(false);
            }
            catch (Exception rollbackFailure)
            {
                throw new InvalidOperationException(
                    $"The {operationLabel} failed and its savepoint could not be restored. The caller transaction is not recoverable here; an outer rollback and fresh unit of work are required.",
                    new AggregateException(failure, rollbackFailure)
                );
            }

            throw;
        }
    }
}
