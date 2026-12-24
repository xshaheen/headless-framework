// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.EntityFramework.Testing;

/// <summary>Database transaction lifecycle operations matched by <see cref="DbTransactionFailureInterceptor"/>.</summary>
[PublicAPI]
[Flags]
public enum DbTransactionOperation
{
    /// <summary>Matches no transaction operations.</summary>
    None = 0,

    /// <summary>Matches starting a transaction (<c>TransactionStarting</c> / <c>TransactionStarted</c>).</summary>
    Begin = 1 << 0,

    /// <summary>Matches committing a transaction (<c>TransactionCommitting</c> / <c>TransactionCommitted</c>).</summary>
    Commit = 1 << 1,

    /// <summary>Matches rolling back a transaction (<c>TransactionRollingBack</c> / <c>TransactionRolledBack</c>).</summary>
    Rollback = 1 << 2,

    /// <summary>Matches creating a savepoint (<c>CreatingSavepoint</c> / <c>CreatedSavepoint</c>).</summary>
    CreateSavepoint = 1 << 3,

    /// <summary>Matches rolling back to a savepoint (<c>RollingBackToSavepoint</c> / <c>RolledBackToSavepoint</c>).</summary>
    RollbackToSavepoint = 1 << 4,

    /// <summary>Matches releasing a savepoint (<c>ReleasingSavepoint</c> / <c>ReleasedSavepoint</c>).</summary>
    ReleaseSavepoint = 1 << 5,

    /// <summary>Matches every savepoint operation.</summary>
    Savepoints = CreateSavepoint | RollbackToSavepoint | ReleaseSavepoint,

    /// <summary>Matches every transaction and savepoint operation.</summary>
    All = Begin | Commit | Rollback | Savepoints,
}
