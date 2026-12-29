// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Caching;
using Headless.Checks;
using Headless.MultiTenancy;
using Headless.UnitOfWork;
using Microsoft.Extensions.DependencyInjection;

namespace Headless.Permissions.Testing;

/// <summary>Seeds permission grants for integration tests directly through <see cref="IPermissionGrantRepository"/>.</summary>
public static class PermissionGrantSeedingExtensions
{
    extension(IServiceProvider services)
    {
        /// <summary>
        /// Grants every name in <paramref name="permissionNames"/> to one subject through
        /// <see cref="IPermissionGrantRepository.InsertManyAsync"/> in a single transaction, then evicts any cached
        /// statuses for those names under <paramref name="tenantId"/>.
        /// </summary>
        /// <param name="permissionNames">The permissions to grant. A repeated name is granted once.</param>
        /// <param name="providerName">The grant provider, such as <see cref="PermissionGrantProviderNames.Role"/>.</param>
        /// <param name="providerKey">The subject within the provider, such as a role name or a user id.</param>
        /// <param name="tenantId">
        /// The tenant that owns the grants, or <see langword="null"/> for the host. It is never taken from the ambient tenant.
        /// </param>
        /// <param name="cancellationToken">The token that cancels the insert.</param>
        /// <remarks>
        /// <para>
        /// The insert writes directly through <see cref="IPermissionGrantRepository"/> without checking whether each
        /// permission is defined or publishing change announcements. Use it in tests only; production code grants
        /// through <see cref="IPermissionManager"/>.
        /// </para>
        /// </remarks>
        /// <exception cref="ArgumentNullException">A required argument is <see langword="null"/>.</exception>
        /// <exception cref="ArgumentException">
        /// <paramref name="providerName"/>, <paramref name="providerKey"/>, or a permission name is empty or white space,
        /// or one of them or <paramref name="tenantId"/> is text some database would not keep unchanged as a key, or
        /// <paramref name="tenantId"/> is empty.
        /// </exception>
        /// <exception cref="InvalidOperationException"><see cref="IPermissionGrantRepository"/> is not registered.</exception>
        public async Task SeedPermissionGrantsAsync(
            IReadOnlyCollection<string> permissionNames,
            string providerName,
            string providerKey,
            string? tenantId,
            CancellationToken cancellationToken = default
        )
        {
            Argument.IsNotNull(services);
            var names = _ValidateAndDeduplicate(permissionNames, providerName, providerKey, tenantId);
            var repository = _GetRepository(services);

            if (names.Length == 0)
            {
                return;
            }

            var records = _BuildRecords(services, names, providerName, providerKey, tenantId);
            var currentTenant = services.GetService<ICurrentTenant>();
            var cache = services.GetService<ICache<PermissionGrantCacheItem>>();

            using (currentTenant?.Change(tenantId))
            {
                await repository.InsertManyAsync(records, cancellationToken).ConfigureAwait(false);
            }

            if (cache is not null && currentTenant is not null)
            {
                await _RemoveCachedAsync(cache, currentTenant, names, providerName, providerKey, tenantId)
                    .ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Grants every name in <paramref name="permissionNames"/> to one subject inside
        /// <paramref name="unitOfWork"/>'s transaction through
        /// <see cref="IPermissionGrantRepository.InsertManyEnlistedAsync"/>, and evicts any cached statuses for those
        /// names under <paramref name="tenantId"/> when the unit completes.
        /// </summary>
        /// <param name="unitOfWork">The active unit of work whose transaction holds the insert.</param>
        /// <param name="permissionNames">The permissions to grant. A repeated name is granted once.</param>
        /// <param name="providerName">The grant provider, such as <see cref="PermissionGrantProviderNames.Role"/>.</param>
        /// <param name="providerKey">The subject within the provider, such as a role name or a user id.</param>
        /// <param name="tenantId">
        /// The tenant that owns the grants, or <see langword="null"/> for the host. It is never taken from the ambient tenant.
        /// </param>
        /// <param name="cancellationToken">The token that cancels the insert.</param>
        /// <remarks>
        /// Commit <paramref name="unitOfWork"/> before the first permission check: cached statuses are evicted after
        /// completion, and a rollback discards the inserted rows without touching the cache. Use it in tests only;
        /// production code grants through <see cref="IPermissionManager"/> or <c>unit.Permissions</c>.
        /// </remarks>
        /// <exception cref="ArgumentNullException">A required argument is <see langword="null"/>.</exception>
        /// <exception cref="ArgumentException">
        /// <paramref name="providerName"/>, <paramref name="providerKey"/>, or a permission name is empty or white space,
        /// or one of them or <paramref name="tenantId"/> is text some database would not keep unchanged as a key, or
        /// <paramref name="tenantId"/> is empty.
        /// </exception>
        /// <exception cref="InvalidOperationException">
        /// <see cref="IPermissionGrantRepository"/> is not registered, or <paramref name="unitOfWork"/> cannot host
        /// the enlisted insert.
        /// </exception>
        public async Task SeedPermissionGrantsAsync(
            IUnitOfWork unitOfWork,
            IReadOnlyCollection<string> permissionNames,
            string providerName,
            string providerKey,
            string? tenantId,
            CancellationToken cancellationToken = default
        )
        {
            Argument.IsNotNull(services);
            Argument.IsNotNull(unitOfWork);
            var names = _ValidateAndDeduplicate(permissionNames, providerName, providerKey, tenantId);
            var repository = _GetRepository(services);

            var currentTenant = services.GetService<ICurrentTenant>();

            if (names.Length == 0)
            {
                // Still enlist so an inactive, disposed, or wrong-database unit fails as the repository contract requires.
                using (currentTenant?.Change(tenantId))
                {
                    await repository.InsertManyEnlistedAsync(unitOfWork, [], cancellationToken).ConfigureAwait(false);
                }

                return;
            }

            var records = _BuildRecords(services, names, providerName, providerKey, tenantId);
            var cache = services.GetService<ICache<PermissionGrantCacheItem>>();

            using (currentTenant?.Change(tenantId))
            {
                await repository.InsertManyEnlistedAsync(unitOfWork, records, cancellationToken).ConfigureAwait(false);
            }

            if (cache is not null && currentTenant is not null)
            {
                unitOfWork.OnCompleted(() =>
                    _RemoveCachedAsync(cache, currentTenant, names, providerName, providerKey, tenantId)
                );
            }
        }
    }

    private static string[] _ValidateAndDeduplicate(
        IReadOnlyCollection<string> permissionNames,
        string providerName,
        string providerKey,
        string? tenantId
    )
    {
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

        return names;
    }

    private static IPermissionGrantRepository _GetRepository(IServiceProvider services)
    {
        return services.GetService<IPermissionGrantRepository>()
            ?? throw new InvalidOperationException(
                $"No '{nameof(IPermissionGrantRepository)}' is registered in the service provider. Call "
                    + "AddHeadlessPermissions(...) with a storage provider (UsePostgreSql / UseSqlServer / UseSqlite) "
                    + "before calling SeedPermissionGrantsAsync."
            );
    }

    private static PermissionGrantRecord[] _BuildRecords(
        IServiceProvider services,
        string[] names,
        string providerName,
        string providerKey,
        string? tenantId
    )
    {
        var createdAt = (services.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow();
        var guidGenerator = services.GetService<IGuidGenerator>();

        return Array.ConvertAll(names, name =>
            PermissionGrantRecord.FromStorage(
                guidGenerator?.Create() ?? Guid.CreateVersion7(createdAt),
                name,
                providerName,
                providerKey,
                isGranted: true,
                tenantId,
                createdAt,
                updatedAt: null
            )
        );
    }

    private static async ValueTask _RemoveCachedAsync(
        ICache<PermissionGrantCacheItem> cache,
        ICurrentTenant currentTenant,
        string[] names,
        string providerName,
        string providerKey,
        string? tenantId
    )
    {
        // Cache keys are scoped by the ambient tenant, which need not be the tenant being seeded. The rows are already
        // committed, so the caller's token must not leave the statuses they replaced in the cache.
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
