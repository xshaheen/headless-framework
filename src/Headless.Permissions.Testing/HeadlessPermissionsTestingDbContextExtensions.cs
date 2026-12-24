// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless.Caching;
using Headless.Checks;
using Headless.MultiTenancy;
using Headless.Permissions;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.EntityFrameworkCore;

/// <summary>Seeds permission grants for integration tests through a <see cref="DbContext"/>.</summary>
[PublicAPI]
public static class HeadlessPermissionsTestingDbContextExtensions
{
    // SQL Server allows 1,000 rows in one VALUES list and 2,100 parameters in one command. A row binds two values of
    // its own (id and name) and shares the rest, so a full statement stays under both limits.
    private const int _MaxRowsPerInsert = 1000;

    /// <summary>
    /// Grants every name in <paramref name="permissionNames"/> to one subject with a single <c>INSERT</c> per 1,000
    /// names, for test setup that would otherwise save a row, and its audit row, for each permission.
    /// </summary>
    /// <param name="db">A context whose model maps the grants with <c>ConfigureHeadlessPermissions</c>.</param>
    /// <param name="permissionNames">The permissions to grant. A repeated name is granted once.</param>
    /// <param name="providerName">The grant provider, such as <see cref="PermissionGrantProviderNames.Role"/>.</param>
    /// <param name="providerKey">The subject within the provider, such as a role name or a user id.</param>
    /// <param name="tenantId">
    /// The tenant that owns the grants, or <see langword="null"/> for the host. It is never taken from the ambient tenant.
    /// </param>
    /// <param name="cancellationToken">The token that cancels the insert.</param>
    /// <remarks>
    /// <para>
    /// The insert runs on the context's connection and joins its current transaction. It does not go through
    /// <c>SaveChanges</c>, so it writes no audit rows, raises no domain events, applies no tenant write guard, and does
    /// not check that a permission is defined. Entities the context tracks are neither saved nor changed. Use it in
    /// tests only; production code grants through <see cref="IPermissionManager"/>.
    /// </para>
    /// <para>
    /// Afterwards it removes the subject's cached statuses for these names, when the context's application services
    /// register the grant cache. Inside a transaction, commit before the first permission check: a check that runs
    /// earlier reads the uncommitted grants as undefined and caches that.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentNullException">A required argument is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="providerName"/>, <paramref name="providerKey"/>, or a permission name is empty or white space, or
    /// one of them or <paramref name="tenantId"/> is text some database would not keep unchanged as a key, or
    /// <paramref name="tenantId"/> is empty.
    /// </exception>
    /// <exception cref="InvalidOperationException">The context's model does not map the grants to one table.</exception>
    /// <exception cref="DbException">
    /// The database rejected the insert, for example because the subject already holds a grant or a denial for a name.
    /// </exception>
    public static async Task SeedPermissionGrantsAsync(
        this DbContext db,
        IReadOnlyCollection<string> permissionNames,
        string providerName,
        string providerKey,
        string? tenantId,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(db);
        Argument.IsNotNull(permissionNames);
        Argument.IsNotNullOrWhiteSpace(providerName);
        Argument.IsPortableKey(providerName);
        Argument.IsNotNullOrWhiteSpace(providerKey);
        Argument.IsPortableKey(providerKey);

        if (tenantId is not null)
        {
            // An empty tenant would store rows no tenant reads, because only null means the host.
            Argument.IsNotNullOrWhiteSpace(tenantId);
            Argument.IsPortableKey(tenantId);
        }

        var names = permissionNames.Distinct(StringComparer.Ordinal).ToArray();

        foreach (var name in names)
        {
            Argument.IsNotNullOrWhiteSpace(name, paramName: nameof(permissionNames));
            Argument.IsPortableKey(name, paramName: nameof(permissionNames));
        }

        var mapping = _FindTableMapping(db);
        var services = db.GetService<IDbContextOptions>()
            .FindExtension<CoreOptionsExtension>()
            ?.ApplicationServiceProvider;
        var createdAt = (services?.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow();

        foreach (var chunk in names.Chunk(_MaxRowsPerInsert))
        {
            var records = Array.ConvertAll(chunk, name =>
                PermissionGrantRecord.FromStorage(
                    Guid.CreateVersion7(createdAt),
                    name,
                    providerName,
                    providerKey,
                    isGranted: true,
                    tenantId,
                    createdAt,
                    updatedAt: null
                )
            );

            await _InsertAsync(db, mapping, records, cancellationToken).ConfigureAwait(false);

            if (services is not null)
            {
                // Per statement, because without a transaction these rows stay when a later statement fails.
                await _RemoveCachedAsync(services, chunk, providerName, providerKey, tenantId).ConfigureAwait(false);
            }
        }
    }

    private static ITableMapping _FindTableMapping(DbContext db)
    {
        var mappings = db.Model.FindEntityType(typeof(PermissionGrantRecord))?.GetTableMappings().ToArray() ?? [];

        return mappings.Length == 1
            ? mappings[0]
            : throw new InvalidOperationException(
                $"The model of '{db.GetType().Name}' does not map '{nameof(PermissionGrantRecord)}' to one table. Call modelBuilder.ConfigureHeadlessPermissions(...) in its OnModelCreating."
            );
    }

    private static async Task _InsertAsync(
        DbContext db,
        ITableMapping mapping,
        PermissionGrantRecord[] records,
        CancellationToken cancellationToken
    )
    {
        var sqlHelper = db.GetService<ISqlGenerationHelper>();
        // The model decides the columns, so a column the framework adds to the grants later is written here too. A
        // shadow property has no value on the record, so the database fills its column.
        var columns = mapping.ColumnMappings.Where(column => !column.Property.IsShadowProperty()).ToArray();
        var parameters = new List<DbParameter>(columns.Length + (records.Length * 2));
        var shared = new Dictionary<string, string>(StringComparer.Ordinal);

        // Only creates the parameters; EF Core builds and runs its own command for the insert.
        await using var factory = db.Database.GetDbConnection().CreateCommand();

        string bind(IColumnMapping column, PermissionGrantRecord record)
        {
            var property = column.Property;
            var name = sqlHelper.GenerateParameterName($"p{parameters.Count.ToString(CultureInfo.InvariantCulture)}");
            var value = property.GetGetter().GetClrValue(record);
            parameters.Add(column.TypeMapping.CreateParameter(factory, name, value, property.IsNullable));

            return name;
        }

        var sql = new StringBuilder("INSERT INTO ")
            .Append(sqlHelper.DelimitIdentifier(mapping.Table.Name, mapping.Table.Schema))
            .Append(" (")
            .AppendJoin(", ", columns.Select(column => sqlHelper.DelimitIdentifier(column.Column.Name)))
            .Append(") VALUES ");

        for (var index = 0; index < records.Length; index++)
        {
            var record = records[index];
            var values = columns.Select(column =>
            {
                if (column.Property.Name is nameof(PermissionGrantRecord.Id) or nameof(PermissionGrantRecord.Name))
                {
                    return bind(column, record);
                }

                if (!shared.TryGetValue(column.Property.Name, out var name))
                {
                    shared[column.Property.Name] = name = bind(column, record);
                }

                return name;
            });

            sql.Append(index > 0 ? ", (" : "(").AppendJoin(", ", values).Append(')');
        }

        await db.Database.ExecuteSqlRawAsync(sql.ToString(), parameters, cancellationToken).ConfigureAwait(false);
    }

    private static async Task _RemoveCachedAsync(
        IServiceProvider services,
        string[] names,
        string providerName,
        string providerKey,
        string? tenantId
    )
    {
        // A context built without the permissions host has no grant cache, and so no stale entry.
        if (
            services.GetService<ICache<PermissionGrantCacheItem>>() is not { } cache
            || services.GetService<ICurrentTenant>() is not { } currentTenant
        )
        {
            return;
        }

        // Cache keys are scoped by the ambient tenant, which need not be the tenant being seeded. The rows are already
        // written, so the caller's token must not leave the statuses they replaced in the cache.
        using (currentTenant.Change(tenantId))
        {
            await cache
                .RemoveAllAsync(
                    names.Select(name => PermissionGrantCacheItem.CalculateCacheKey(name, providerName, providerKey)),
                    CancellationToken.None
                )
                .ConfigureAwait(false);
        }
    }
}
