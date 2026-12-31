// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.UnitOfWork;

namespace Headless.AuditLog;

/// <summary>
/// Explicit audit logging for non-mutation events such as data reads,
/// PII reveals, cross-tenant access, and other business-significant actions.
/// </summary>
/// <typeparam name="TContext">
/// The persistence context type that owns the audit log table. Typed at this level so that
/// multi-context applications resolve a distinct <see cref="IAuditLog{TContext}"/> per context
/// instead of binding to whichever context happened to register first.
/// </typeparam>
/// <remarks>
/// <typeparamref name="TContext"/> is the EF Core <c>DbContext</c> type that owns the audit log table.
/// No EF constraint is applied here so this abstractions package can stay free of the EF Core dependency.
/// </remarks>
public interface IAuditLog<TContext>
{
    /// <summary>
    /// Records an explicit audit event that commits or rolls back with the caller's changes. Entity Framework storage
    /// adds the entry to the scope's <typeparamref name="TContext"/>, and it persists with the next <c>SaveChanges</c>
    /// call. PostgreSQL and SQL Server storage write it immediately, in the transaction of the scope's
    /// <typeparamref name="TContext"/>.
    /// </summary>
    /// <param name="request">The action and optional event metadata to record.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <exception cref="ArgumentNullException"><paramref name="request"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException">
    /// PostgreSQL or SQL Server storage finds no transaction to join and
    /// <see cref="AuditLogOptions.MissingTransactionStrategy"/> is <see cref="MissingTransactionStrategy.Throw"/>.
    /// </exception>
    Task LogAsync(AuditLogWriteRequest request, CancellationToken cancellationToken = default);

    /// <summary>
    /// Records an explicit audit event inside <paramref name="unitOfWork"/>'s transaction, so it commits or rolls back
    /// with the unit. Every storage writes the row before the call returns, with no <c>SaveChanges</c> call, and leaves
    /// the scope's <typeparamref name="TContext"/> alone.
    /// </summary>
    /// <remarks>
    /// Use it where you hold a unit you did not begin on <typeparamref name="TContext"/>, such as one over a raw ADO.NET
    /// transaction. The unit must run on the database that holds the audit table.
    /// <see cref="AuditLogOptions.MissingTransactionStrategy"/> does not apply: a unit the row cannot join is refused.
    /// A replay of the block that owns the unit writes the row again. On a unit that only observes someone else's
    /// transaction, the call also calls <see cref="IUnitOfWork.PreventRetry()"/>, because the transaction's owner can
    /// replay without running this call.
    /// </remarks>
    /// <param name="unitOfWork">The active unit whose transaction the row joins.</param>
    /// <param name="request">The action and optional event metadata to record.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="unitOfWork"/> or <paramref name="request"/> is <see langword="null"/>.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// <paramref name="unitOfWork"/> is not active, carries no live relational transaction, or runs on another database
    /// than the audit log. On EF Core storage, also when the options of <typeparamref name="TContext"/> supply a
    /// connection that the context owns.
    /// </exception>
    Task LogAsync(IUnitOfWork unitOfWork, AuditLogWriteRequest request, CancellationToken cancellationToken = default);
}
