// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.UnitOfWork;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;

namespace Headless.DistributedLocks.SqlServer;

/// <summary>
/// The SQL Server <c>unit.TransactionLocks</c> feature: takes <c>sp_getapplock @LockOwner = 'Transaction'</c> with
/// <c>@LockMode = 'Shared'</c> or <c>'Exclusive'</c> on the unit's own <see cref="SqlTransaction" />, encoding each
/// resource exactly as the session-scoped provider does so both mutually exclude on one logical name.
/// </summary>
/// <remarks>
/// A set of two or more is all-or-nothing: when a resource is contended past the budget or its acquire fails, the
/// locks the call newly granted are released with <c>sp_releaseapplock</c> in reverse order. A savepoint would not
/// do here, because rolling back to one does not release the locks taken after it.
/// </remarks>
internal sealed class SqlServerUnitOfWorkTransactionLocks(
    IOptions<SqlServerDistributedLockOptions> options,
    IOptions<DistributedLockOptions> lockOptions
) : IUnitOfWorkTransactionLocks
{
    private const string _Operation = "transaction-scoped SQL Server lock";

    public ValueTask<bool> TryAcquireAsync(
        IUnitOfWork unitOfWork,
        IReadOnlyList<DistributedReadWriteLockRequest> canonicalRequests,
        TimeSpan acquireTimeout,
        CancellationToken cancellationToken
    )
    {
        var resources = _Encode(canonicalRequests, lockOptions.Value.KeyPrefix);
        var transaction = UnitOfWorkTransactions.RequireTransaction<SqlTransaction>(unitOfWork, _Operation);

        return SqlServerApplicationLock.TryAcquireTransactionSetAsync(
            transaction,
            resources,
            acquireTimeout,
            options.Value.CommandTimeout,
            cancellationToken
        );
    }

    public bool TryAcquire(
        IUnitOfWork unitOfWork,
        IReadOnlyList<DistributedReadWriteLockRequest> canonicalRequests,
        TimeSpan acquireTimeout
    )
    {
        var resources = _Encode(canonicalRequests, lockOptions.Value.KeyPrefix);
        var transaction = UnitOfWorkTransactions.RequireTransaction<SqlTransaction>(unitOfWork, _Operation);

        return SqlServerApplicationLock.TryAcquireTransactionSet(
            transaction,
            resources,
            acquireTimeout,
            options.Value.CommandTimeout
        );
    }

    private static (string LogicalResource, string EncodedResource, bool IsShared)[] _Encode(
        IReadOnlyList<DistributedReadWriteLockRequest> canonicalRequests,
        string keyPrefix
    )
    {
        Argument.IsNotNullOrEmpty(canonicalRequests);

        var resources = new (string LogicalResource, string EncodedResource, bool IsShared)[canonicalRequests.Count];

        for (var i = 0; i < resources.Length; i++)
        {
            var request = Argument.IsNotNull(canonicalRequests[i], paramName: nameof(canonicalRequests));
            var resource = Argument.IsNotNullOrWhiteSpace(request.Resource, paramName: nameof(canonicalRequests));
            Argument.IsNotDefault(request.Mode, paramName: nameof(canonicalRequests));
            Argument.IsInEnum(request.Mode, paramName: nameof(canonicalRequests));

            // Mirror the session provider's encoding (KeyPrefix + resource) so both derive an identical @Resource
            // and mutually exclude on the same logical resource name.
            resources[i] = (
                resource,
                SqlServerResourceName.Encode(keyPrefix + resource),
                request.Mode is DistributedLockMode.Read
            );
        }

        return resources;
    }
}
