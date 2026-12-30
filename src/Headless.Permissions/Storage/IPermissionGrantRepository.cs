// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.UnitOfWork;

namespace Headless.Permissions;

/// <summary>
/// Storage contract for persisting and querying permission grant records. Implemented by the PostgreSQL,
/// SQL Server, and SQLite provider packages.
/// </summary>
/// <remarks>
/// <see cref="SaveIfVersionAsync"/> defaults to throwing <see cref="NotSupportedException" />, so a versioned write
/// through a repository that cannot check the version is refused, never silently unversioned.
/// The enlisted members (<c>*EnlistedAsync</c>) run inside a caller's <see cref="IUnitOfWork" />. Every implementation
/// supplies <see cref="SaveIfVersionEnlistedAsync"/>; the others default to throwing <see cref="NotSupportedException" />,
/// and <c>unit.Permissions</c> then refuses before any write.
/// </remarks>
public interface IPermissionGrantRepository
{
    /// <summary>
    /// Finds a single grant record by the (name, providerName, providerKey) composite key.
    /// Returns <see langword="null"/> when no matching record exists.
    /// </summary>
    /// <param name="name">Permission name.</param>
    /// <param name="providerName">The grant provider name (e.g. <c>"User"</c> or <c>"Role"</c>).</param>
    /// <param name="providerKey">The provider-specific subject key (e.g. user id or role name).</param>
    Task<PermissionGrantRecord?> FindAsync(
        string name,
        string providerName,
        string providerKey,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Returns all grant records for a given provider/subject, regardless of permission name. Useful for loading
    /// the full grant set for a single principal.
    /// </summary>
    /// <param name="providerName">The grant provider type name.</param>
    /// <param name="providerKey">The provider-specific subject key.</param>
    Task<List<PermissionGrantRecord>> GetListAsync(
        string providerName,
        string providerKey,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Returns all grant records for all specified <paramref name="providerKeys"/> of <paramref name="providerName"/>
    /// in the current tenant, in a single query.
    /// </summary>
    /// <param name="providerName">The grant provider type name.</param>
    /// <param name="providerKeys">The provider-specific subject keys.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <exception cref="NotSupportedException">This storage cannot query multiple provider keys in one batch.</exception>
    Task<List<PermissionGrantRecord>> GetListAsync(
        string providerName,
        IReadOnlyCollection<string> providerKeys,
        CancellationToken cancellationToken = default
    )
    {
        throw _NotBulkQueryable();
    }

    /// <summary>
    /// Returns all grant records whose provider key starts with <paramref name="providerKeyPrefix"/> for
    /// <paramref name="providerName"/> in the current tenant. SQL <c>LIKE</c> wildcard characters in the prefix are
    /// matched literally.
    /// </summary>
    /// <param name="providerName">The grant provider type name.</param>
    /// <param name="providerKeyPrefix">The literal provider-key prefix to match.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <exception cref="NotSupportedException">This storage cannot query grants by provider key prefix.</exception>
    Task<List<PermissionGrantRecord>> GetListByProviderKeyPrefixAsync(
        string providerName,
        string providerKeyPrefix,
        CancellationToken cancellationToken = default
    )
    {
        throw _NotBulkQueryable();
    }

    /// <summary>
    /// Returns grant records for the specified permission <paramref name="names"/> scoped to a single
    /// provider/subject. Prefer this overload for batch permission checks to avoid N+1 queries.
    /// </summary>
    /// <param name="names">The permission names to look up. Must not be <see langword="null"/>.</param>
    /// <param name="providerName">The grant provider type name.</param>
    /// <param name="providerKey">The provider-specific subject key.</param>
    Task<List<PermissionGrantRecord>> GetListAsync(
        IReadOnlyCollection<string> names,
        string providerName,
        string providerKey,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Returns grant records for the specified permission <paramref name="names"/> scoped to several
    /// subjects of one provider, in a single query. This is the one-call read for checks that span every
    /// target of a provider, such as every role a user holds.
    /// </summary>
    /// <param name="names">The permission names to look up. Must not be <see langword="null"/>.</param>
    /// <param name="providerName">The grant provider type name.</param>
    /// <param name="providerKeys">The provider-specific subject keys. Must not be <see langword="null"/> or empty.</param>
    Task<List<PermissionGrantRecord>> GetListAsync(
        IReadOnlyCollection<string> names,
        string providerName,
        IReadOnlyCollection<string> providerKeys,
        CancellationToken cancellationToken = default
    );

    /// <summary>Inserts a single new grant record.</summary>
    Task InsertAsync(PermissionGrantRecord permissionGrant, CancellationToken cancellationToken = default);

    /// <summary>Inserts multiple new grant records in a single batch.</summary>
    Task InsertManyAsync(
        IEnumerable<PermissionGrantRecord> permissionGrants,
        CancellationToken cancellationToken = default
    );

    /// <summary>Deletes a single grant record.</summary>
    Task DeleteAsync(PermissionGrantRecord permissionGrant, CancellationToken cancellationToken);

    /// <summary>Deletes multiple grant records in a single batch.</summary>
    Task DeleteManyAsync(
        IReadOnlyCollection<PermissionGrantRecord> permissionGrants,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Deletes <paramref name="deleted" />, then inserts <paramref name="inserted" />, in one transaction: either every
    /// change persists or none does.
    /// </summary>
    /// <remarks>
    /// Records are insert-only, so flipping a grant to a denial (or back) replaces its row. The replacement shares the
    /// old row's unique key, so the delete runs first, and both commit together: a failure between two separate
    /// commits would leave no row, and the permission would fall through to a lower-priority provider instead of
    /// keeping its explicit state. Deletes are scoped to the current tenant, as <see cref="DeleteManyAsync" /> is.
    /// </remarks>
    /// <param name="inserted">The new records to insert.</param>
    /// <param name="deleted">The existing records to delete.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    Task SaveAsync(
        IReadOnlyCollection<PermissionGrantRecord> inserted,
        IReadOnlyCollection<PermissionGrantRecord> deleted,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Deletes and inserts the given records in one transaction, but only while the group of
    /// <paramref name="names"/> for the target in the current tenant still has <paramref name="expectedVersion"/>.
    /// </summary>
    /// <remarks>
    /// Read the group's records of the current tenant inside the transaction, compute
    /// <see cref="PermissionGrantVersion.Compute"/> over them, and throw <see cref="System.Data.DBConcurrencyException"/>
    /// before writing anything when it differs. The transaction must also keep a concurrent writer from changing a
    /// stored or an absent name of the group between that read and the commit (the built-in stores lock the target's row
    /// in the scope table before they read, as every other write to the target does). Delete before insert: a
    /// replacement reuses the deleted record's unique key.
    /// </remarks>
    /// <param name="names">The permission names of the group the version covers.</param>
    /// <param name="providerName">The grant provider type name.</param>
    /// <param name="providerKey">The provider-specific subject key.</param>
    /// <param name="expectedVersion">The version the caller read.</param>
    /// <param name="inserted">The new records to insert.</param>
    /// <param name="deleted">The existing records to delete.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <exception cref="System.Data.DBConcurrencyException">The group's version is no longer <paramref name="expectedVersion"/>.</exception>
    /// <exception cref="NotSupportedException">This storage cannot write a versioned group.</exception>
    Task<string> SaveIfVersionAsync(
        IReadOnlyCollection<string> names,
        string providerName,
        string providerKey,
        string expectedVersion,
        IReadOnlyCollection<PermissionGrantRecord> inserted,
        IReadOnlyCollection<PermissionGrantRecord> deleted,
        CancellationToken cancellationToken = default
    )
    {
        throw new NotSupportedException(
            "The configured permission grant repository cannot write a versioned group. Use the PostgreSQL, SQL Server, "
                + "or SQLite permissions storage, or implement SaveIfVersionAsync."
        );
    }

    /// <summary>
    /// Returns all grant records for a given provider/subject, read inside <paramref name="unitOfWork" />'s
    /// transaction so the read sees the unit's own uncommitted writes.
    /// </summary>
    /// <param name="unitOfWork">The unit whose transaction runs the read.</param>
    /// <param name="providerName">The grant provider type name.</param>
    /// <param name="providerKey">The provider-specific subject key.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <exception cref="InvalidOperationException">The unit cannot host the read.</exception>
    /// <exception cref="NotSupportedException">This storage cannot run inside a unit of work.</exception>
    Task<List<PermissionGrantRecord>> GetListEnlistedAsync(
        IUnitOfWork unitOfWork,
        string providerName,
        string providerKey,
        CancellationToken cancellationToken
    )
    {
        throw _NotEnlistable();
    }

    /// <summary>
    /// Returns all grant records for all specified <paramref name="providerKeys"/> of <paramref name="providerName"/>,
    /// read inside <paramref name="unitOfWork" />'s transaction.
    /// </summary>
    /// <param name="unitOfWork">The unit whose transaction runs the read.</param>
    /// <param name="providerName">The grant provider type name.</param>
    /// <param name="providerKeys">The provider-specific subject keys.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <exception cref="InvalidOperationException">The unit cannot host the read.</exception>
    /// <exception cref="NotSupportedException">This storage cannot run inside a unit of work.</exception>
    Task<List<PermissionGrantRecord>> GetListEnlistedAsync(
        IUnitOfWork unitOfWork,
        string providerName,
        IReadOnlyCollection<string> providerKeys,
        CancellationToken cancellationToken
    )
    {
        throw _NotEnlistable();
    }

    /// <summary>
    /// Returns all grant records whose provider key starts with <paramref name="providerKeyPrefix"/> for
    /// <paramref name="providerName"/>, read inside <paramref name="unitOfWork" />'s transaction.
    /// </summary>
    /// <param name="unitOfWork">The unit whose transaction runs the read.</param>
    /// <param name="providerName">The grant provider type name.</param>
    /// <param name="providerKeyPrefix">The literal provider-key prefix to match.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <exception cref="InvalidOperationException">The unit cannot host the read.</exception>
    /// <exception cref="NotSupportedException">This storage cannot run inside a unit of work.</exception>
    Task<List<PermissionGrantRecord>> GetListByProviderKeyPrefixEnlistedAsync(
        IUnitOfWork unitOfWork,
        string providerName,
        string providerKeyPrefix,
        CancellationToken cancellationToken
    )
    {
        throw _NotEnlistable();
    }

    /// <summary>
    /// Returns grant records for the specified permission <paramref name="names"/> scoped to a single
    /// provider/subject, read inside <paramref name="unitOfWork" />'s transaction.
    /// </summary>
    /// <param name="unitOfWork">The unit whose transaction runs the read.</param>
    /// <param name="names">The permission names to look up.</param>
    /// <param name="providerName">The grant provider type name.</param>
    /// <param name="providerKey">The provider-specific subject key.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <exception cref="InvalidOperationException">The unit cannot host the read.</exception>
    /// <exception cref="NotSupportedException">This storage cannot run inside a unit of work.</exception>
    Task<List<PermissionGrantRecord>> GetListEnlistedAsync(
        IUnitOfWork unitOfWork,
        IReadOnlyCollection<string> names,
        string providerName,
        string providerKey,
        CancellationToken cancellationToken
    )
    {
        throw _NotEnlistable();
    }

    /// <summary>
    /// Returns grant records for the specified permission <paramref name="names"/> scoped to several
    /// subjects of one provider, read inside <paramref name="unitOfWork" />'s transaction.
    /// </summary>
    /// <param name="unitOfWork">The unit whose transaction runs the read.</param>
    /// <param name="names">The permission names to look up. Must not be <see langword="null"/>.</param>
    /// <param name="providerName">The grant provider type name.</param>
    /// <param name="providerKeys">The provider-specific subject keys. Must not be <see langword="null"/>.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <exception cref="InvalidOperationException">The unit cannot host the read.</exception>
    /// <exception cref="NotSupportedException">This storage cannot run inside a unit of work.</exception>
    Task<List<PermissionGrantRecord>> GetListEnlistedAsync(
        IUnitOfWork unitOfWork,
        IReadOnlyCollection<string> names,
        string providerName,
        IReadOnlyCollection<string> providerKeys,
        CancellationToken cancellationToken
    )
    {
        throw _NotEnlistable();
    }

    /// <summary>Inserts grant records inside <paramref name="unitOfWork" />'s transaction.</summary>
    /// <param name="unitOfWork">The unit whose transaction holds the insert.</param>
    /// <param name="permissionGrants">The records to insert.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <exception cref="InvalidOperationException">The unit cannot host the write.</exception>
    /// <exception cref="NotSupportedException">This storage cannot run inside a unit of work.</exception>
    Task InsertManyEnlistedAsync(
        IUnitOfWork unitOfWork,
        IEnumerable<PermissionGrantRecord> permissionGrants,
        CancellationToken cancellationToken
    )
    {
        throw _NotEnlistable();
    }

    /// <summary>Deletes grant records inside <paramref name="unitOfWork" />'s transaction.</summary>
    /// <param name="unitOfWork">The unit whose transaction holds the delete.</param>
    /// <param name="permissionGrants">The records to delete.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <exception cref="InvalidOperationException">The unit cannot host the write.</exception>
    /// <exception cref="NotSupportedException">This storage cannot run inside a unit of work.</exception>
    Task DeleteManyEnlistedAsync(
        IUnitOfWork unitOfWork,
        IReadOnlyCollection<PermissionGrantRecord> permissionGrants,
        CancellationToken cancellationToken
    )
    {
        throw _NotEnlistable();
    }

    /// <summary>
    /// Deletes and inserts the given records inside <paramref name="unitOfWork" />'s transaction, but only while the
    /// group of <paramref name="names"/> for the target in the current tenant still has
    /// <paramref name="expectedVersion"/>.
    /// </summary>
    /// <remarks>
    /// The caller chose the transaction's isolation level, so do not rely on it. Before the version check, keep every
    /// other transaction from changing a stored or an absent name of the group until the unit ends (the built-in stores
    /// lock the target's row in the scope table, as every other write to the target does). Read the group's records of
    /// the current tenant inside the transaction, compute <see cref="PermissionGrantVersion.Compute"/> over them, and
    /// throw <see cref="System.Data.DBConcurrencyException"/> before changing a grant when it differs. Delete before
    /// insert. Never commit, roll back, or retry: the unit's owner decides its outcome.
    /// </remarks>
    /// <param name="unitOfWork">The unit whose transaction holds the write.</param>
    /// <param name="names">The permission names of the group the version covers.</param>
    /// <param name="providerName">The grant provider type name.</param>
    /// <param name="providerKey">The provider-specific subject key.</param>
    /// <param name="expectedVersion">The version the caller read.</param>
    /// <param name="inserted">The new records to insert.</param>
    /// <param name="deleted">The existing records to delete.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>The group's version after the write, computed inside the transaction.</returns>
    /// <exception cref="System.Data.DBConcurrencyException">The group's version is no longer <paramref name="expectedVersion"/>.</exception>
    /// <exception cref="InvalidOperationException">The unit cannot host the write.</exception>
    Task<string> SaveIfVersionEnlistedAsync(
        IUnitOfWork unitOfWork,
        IReadOnlyCollection<string> names,
        string providerName,
        string providerKey,
        string expectedVersion,
        IReadOnlyCollection<PermissionGrantRecord> inserted,
        IReadOnlyCollection<PermissionGrantRecord> deleted,
        CancellationToken cancellationToken
    );

    private static NotSupportedException _NotEnlistable()
    {
        return new NotSupportedException(
            "The configured permission grant repository cannot run inside a unit of work. Use the PostgreSQL, SQL Server, "
                + "or SQLite permissions storage, or write through the injected IPermissionManager."
        );
    }

    private static NotSupportedException _NotBulkQueryable()
    {
        return new NotSupportedException(
            "The configured permission grant repository does not implement multi-key or prefix queries. Use the PostgreSQL, "
                + "SQL Server, or SQLite permissions storage, or implement the bulk read members."
        );
    }
}
