// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using Headless.Checks;
using Headless.Context;
using Headless.Messaging;
using Headless.MultiTenancy;
using Headless.Permissions.Resources;
using Headless.Primitives;
using Headless.UnitOfWork;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Headless.Permissions;

/// <summary>
/// Default <see cref="IPermissionManager"/> implementation. Delegates resolution to the registered
/// <see cref="IPermissionGrantProvider"/> chain using AWS IAM-style rules: an explicit <c>Prohibited</c>
/// from any provider overrides all grants; the default is deny. Also backs <c>unit.Permissions</c>
/// (<see cref="IUnitOfWorkPermissions"/>), whose writes run inside the caller's unit of work.
/// </summary>
internal sealed class PermissionManager(
    IPermissionDefinitionManager definitionManager,
    IPermissionGrantProviderManager grantProviderManager,
    IPermissionGrantStore grantStore,
    IPermissionErrorsDescriptor errorsDescriptor,
    IHostIdentityAccessor hostIdentity,
    ICurrentTenant currentTenant,
    IBus? bus = null,
    ILogger<PermissionManager>? logger = null
) : IPermissionManager, IUnitOfWorkPermissions
{
    // A system message: a change made from host scope carries no tenant, and its announcement must still reach peers
    // when the host requires a tenant on every publish.
    private static readonly PublishOptions _ChangedPublishOptions = new() { IsSystemMessage = true };

    private readonly ILogger _logger = logger ?? NullLogger<PermissionManager>.Instance;

    public async Task<GrantedPermissionResult> GetAsync(
        Permission permission,
        ICurrentUser currentUser,
        string? providerName = null,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(permission);

        var definition = await definitionManager.FindAsync(permission.Name, cancellationToken).ConfigureAwait(false);

        if (definition?.IsEnabled != true)
        {
            return new(permission.Name, isGranted: false);
        }

        var result = await _CoreGetOrDefaultAsync([definition], currentUser, providerName, cancellationToken)
            .ConfigureAwait(false);

        return result[0];
    }

    public async Task<IReadOnlyList<GrantedPermissionResult>> GetAllAsync(
        IReadOnlyCollection<Permission> permissions,
        ICurrentUser currentUser,
        string? providerName = null,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(permissions);
        Argument.IsNotNull(currentUser);

        if (permissions.Count == 0)
        {
            return [];
        }

        var existPermissions = new List<PermissionDefinition>();
        var undefinedPermissions = new List<string>();

        // One result per name: a grant provider keys its statuses by name and refuses a repeated one.
        foreach (
            var permissionName in Argument.HasNoNulls(permissions).Select(x => x.Name).Distinct(StringComparer.Ordinal)
        )
        {
            var permission = await definitionManager.FindAsync(permissionName, cancellationToken).ConfigureAwait(false);

            if (permission is not null)
            {
                existPermissions.Add(permission);
            }
            else
            {
                undefinedPermissions.Add(permissionName);
            }
        }

        if (existPermissions.Count == 0)
        {
            return undefinedPermissions.ConvertAll(name => new GrantedPermissionResult(name, isGranted: false));
        }

        var result = await _CoreGetOrDefaultAsync(existPermissions, currentUser, providerName, cancellationToken)
            .ConfigureAwait(false);

        result.AddRange(undefinedPermissions.Select(name => new GrantedPermissionResult(name, isGranted: false)));

        return result;
    }

    public async Task<IReadOnlyList<GrantedPermissionResult>> GetAllAsync(
        ICurrentUser currentUser,
        string? providerName = null,
        CancellationToken cancellationToken = default
    )
    {
        var allDefinitions = await definitionManager.GetPermissionsAsync(cancellationToken).ConfigureAwait(false);
        var result = await _CoreGetOrDefaultAsync(allDefinitions, currentUser, providerName, cancellationToken)
            .ConfigureAwait(false);

        return result;
    }

    public async Task SetAndCommitAsync(
        Permission permission,
        string providerName,
        string providerKey,
        bool isGranted,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(permission);

        var (provider, definition) = await _ResolveAsync(permission.Name, providerName, cancellationToken)
            .ConfigureAwait(false);

        await provider.SetAsync(definition, providerKey, isGranted, cancellationToken).ConfigureAwait(false);
        await _PublishChangedAsync([permission.Name], providerName, providerKey).ConfigureAwait(false);
    }

    public async Task SetAndCommitAsync(
        IReadOnlyCollection<Permission> permissions,
        string providerName,
        string providerKey,
        bool isGranted,
        CancellationToken cancellationToken = default
    )
    {
        var (provider, definedPermissions) = await _ResolveAsync(_Names(permissions), providerName, cancellationToken)
            .ConfigureAwait(false);

        await provider.SetAsync(definedPermissions, providerKey, isGranted, cancellationToken).ConfigureAwait(false);

        var changedNames = definedPermissions.Select(x => x.Name).ToArray();
        await _PublishChangedAsync(changedNames, providerName, providerKey).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<VersionedPermissionGrants> GetVersionedAsync(
        IReadOnlyCollection<Permission> permissions,
        string providerName,
        string providerKey,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNullOrEmpty(permissions);

        var (provider, definitions) = await _ResolveAsync(_Names(permissions), providerName, cancellationToken)
            .ConfigureAwait(false);

        return await provider.GetVersionedAsync(definitions, providerKey, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<string> SetVersionedAndCommitAsync(
        IReadOnlyDictionary<string, bool?> grants,
        string providerName,
        string providerKey,
        string expectedVersion,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNullOrEmpty(grants);
        Argument.IsNotNullOrWhiteSpace(expectedVersion);

        var (provider, permissions) = await _ResolveAsync([.. grants.Keys], providerName, cancellationToken)
            .ConfigureAwait(false);

        var writes = permissions.ConvertAll(permission => new KeyValuePair<PermissionDefinition, bool?>(
            permission,
            grants[permission.Name]
        ));

        string committedVersion;

        try
        {
            committedVersion = await provider
                .SetVersionedAsync(writes, providerKey, expectedVersion, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (DBConcurrencyException exception)
        {
            throw new VersionMismatchException(
                errorsDescriptor.VersionMismatch(providerName),
                innerException: exception
            );
        }

        await _PublishChangedAsync([.. grants.Keys], providerName, providerKey).ConfigureAwait(false);

        return committedVersion;
    }

    public async Task UnsetAndCommitAsync(
        Permission permission,
        string providerName,
        string providerKey,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(permission);

        var provider = await _EnsureUnsettableAsync([permission.Name], providerName, providerKey, cancellationToken)
            .ConfigureAwait(false);

        var removedNames = await provider
            .UnsetAsync([permission.Name], providerKey, cancellationToken)
            .ConfigureAwait(false);

        await _PublishChangedAsync([.. removedNames], providerName, providerKey).ConfigureAwait(false);
    }

    public async Task UnsetAndCommitAsync(
        IReadOnlyCollection<Permission> permissions,
        string providerName,
        string providerKey,
        CancellationToken cancellationToken = default
    )
    {
        var permissionNames = _Names(permissions);

        var provider = await _EnsureUnsettableAsync(permissionNames, providerName, providerKey, cancellationToken)
            .ConfigureAwait(false);

        var removedNames = await provider
            .UnsetAsync(permissionNames, providerKey, cancellationToken)
            .ConfigureAwait(false);

        await _PublishChangedAsync([.. removedNames], providerName, providerKey).ConfigureAwait(false);
    }

    public async Task DeleteAndCommitAsync(
        string providerName,
        string providerKey,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(providerName);
        Argument.IsPortableKey(providerName);
        Argument.IsNotNull(providerKey);
        Argument.IsPortableKey(providerKey);

        var provider = _FindProviderOrDefault(providerName);

        var removedNames = provider is null
            ? await grantStore.DeleteAsync(providerName, providerKey, cancellationToken).ConfigureAwait(false)
            : await provider.DeleteAllAsync(providerKey, cancellationToken).ConfigureAwait(false);

        // Every removed name rather than a wildcard: a receiver should be able to match on the names it holds without
        // knowing what else this provider scope contained.
        await _PublishChangedAsync([.. removedNames], providerName, providerKey).ConfigureAwait(false);
    }

    public async Task DeleteAndCommitAsync(
        string providerName,
        IReadOnlyCollection<string> providerKeys,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNullOrWhiteSpace(providerName);
        Argument.IsPortableKey(providerName);
        Argument.IsNotNull(providerKeys);

        foreach (var providerKey in providerKeys)
        {
            Argument.IsNotNullOrEmpty(providerKey, paramName: nameof(providerKeys));
            Argument.IsPortableKey(providerKey, paramName: nameof(providerKeys));
        }

        if (providerKeys.Count == 0)
        {
            return;
        }

        var provider = _FindProviderOrDefault(providerName);

        var removedByKey = provider is null
            ? await grantStore.DeleteAsync(providerName, providerKeys, cancellationToken).ConfigureAwait(false)
            : await provider.DeleteAllAsync(providerKeys, cancellationToken).ConfigureAwait(false);

        await _PublishChangedBatchAsync(removedByKey, providerName).ConfigureAwait(false);
    }

    public async Task DeleteByProviderKeyPrefixAndCommitAsync(
        string providerName,
        string providerKeyPrefix,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNullOrWhiteSpace(providerName);
        Argument.IsPortableKey(providerName);
        Argument.IsNotNullOrWhiteSpace(providerKeyPrefix);
        Argument.IsPortableKey(providerKeyPrefix);

        var provider = _FindProviderOrDefault(providerName);

        var removedByKey = provider is null
            ? await grantStore
                .DeleteByProviderKeyPrefixAsync(providerName, providerKeyPrefix, cancellationToken)
                .ConfigureAwait(false)
            : await provider.DeleteByProviderKeyPrefixAsync(providerKeyPrefix, cancellationToken).ConfigureAwait(false);

        await _PublishChangedBatchAsync(removedByKey, providerName).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task SetAsync(
        IUnitOfWork unitOfWork,
        Permission permission,
        string providerName,
        string providerKey,
        bool isGranted,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(unitOfWork);
        Argument.IsNotNull(permission);

        var (provider, definition) = await _ResolveAsync(permission.Name, providerName, cancellationToken)
            .ConfigureAwait(false);

        await _Enlistable(provider)
            .SetEnlistedAsync(unitOfWork, [definition], providerKey, isGranted, cancellationToken)
            .ConfigureAwait(false);

        _PublishChangedAfterCommit(unitOfWork, [permission.Name], providerName, providerKey);
    }

    /// <inheritdoc/>
    public async Task SetAsync(
        IUnitOfWork unitOfWork,
        IReadOnlyCollection<Permission> permissions,
        string providerName,
        string providerKey,
        bool isGranted,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(unitOfWork);

        var (provider, definedPermissions) = await _ResolveAsync(_Names(permissions), providerName, cancellationToken)
            .ConfigureAwait(false);

        await _Enlistable(provider)
            .SetEnlistedAsync(unitOfWork, definedPermissions, providerKey, isGranted, cancellationToken)
            .ConfigureAwait(false);

        _PublishChangedAfterCommit(unitOfWork, [.. definedPermissions.Select(x => x.Name)], providerName, providerKey);
    }

    /// <inheritdoc/>
    public async Task<string> SetVersionedAsync(
        IUnitOfWork unitOfWork,
        IReadOnlyDictionary<string, bool?> grants,
        string providerName,
        string providerKey,
        string expectedVersion,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(unitOfWork);
        Argument.IsNotNullOrEmpty(grants);
        Argument.IsNotNullOrWhiteSpace(expectedVersion);

        var (provider, permissions) = await _ResolveAsync([.. grants.Keys], providerName, cancellationToken)
            .ConfigureAwait(false);

        var enlistable = _Enlistable(provider);

        var writes = permissions.ConvertAll(permission => new KeyValuePair<PermissionDefinition, bool?>(
            permission,
            grants[permission.Name]
        ));

        string version;

        try
        {
            version = await enlistable
                .SetVersionedEnlistedAsync(unitOfWork, writes, providerKey, expectedVersion, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (DBConcurrencyException exception)
        {
            throw new VersionMismatchException(
                errorsDescriptor.VersionMismatch(providerName),
                innerException: exception
            );
        }

        _PublishChangedAfterCommit(unitOfWork, [.. grants.Keys], providerName, providerKey);

        return version;
    }

    /// <inheritdoc/>
    public async Task UnsetAsync(
        IUnitOfWork unitOfWork,
        Permission permission,
        string providerName,
        string providerKey,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(unitOfWork);
        Argument.IsNotNull(permission);

        var provider = await _EnsureUnsettableAsync([permission.Name], providerName, providerKey, cancellationToken)
            .ConfigureAwait(false);

        var removedNames = await _Enlistable(provider)
            .UnsetEnlistedAsync(unitOfWork, [permission.Name], providerKey, cancellationToken)
            .ConfigureAwait(false);

        _PublishChangedAfterCommit(unitOfWork, [.. removedNames], providerName, providerKey);
    }

    /// <inheritdoc/>
    public async Task UnsetAsync(
        IUnitOfWork unitOfWork,
        IReadOnlyCollection<Permission> permissions,
        string providerName,
        string providerKey,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(unitOfWork);

        var permissionNames = _Names(permissions);

        var provider = await _EnsureUnsettableAsync(permissionNames, providerName, providerKey, cancellationToken)
            .ConfigureAwait(false);

        var removedNames = await _Enlistable(provider)
            .UnsetEnlistedAsync(unitOfWork, permissionNames, providerKey, cancellationToken)
            .ConfigureAwait(false);

        _PublishChangedAfterCommit(unitOfWork, [.. removedNames], providerName, providerKey);
    }

    /// <inheritdoc/>
    public async Task DeleteAsync(
        IUnitOfWork unitOfWork,
        string providerName,
        string providerKey,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(unitOfWork);
        Argument.IsNotNull(providerName);
        Argument.IsPortableKey(providerName);
        Argument.IsNotNull(providerKey);
        Argument.IsPortableKey(providerKey);

        var provider = _FindProviderOrDefault(providerName);

        var removedNames = provider is null
            ? await grantStore
                .DeleteEnlistedAsync(unitOfWork, providerName, providerKey, cancellationToken)
                .ConfigureAwait(false)
            : await _Enlistable(provider)
                .DeleteAllEnlistedAsync(unitOfWork, providerKey, cancellationToken)
                .ConfigureAwait(false);

        _PublishChangedAfterCommit(unitOfWork, [.. removedNames], providerName, providerKey);
    }

    /// <inheritdoc/>
    public async Task DeleteAsync(
        IUnitOfWork unitOfWork,
        string providerName,
        IReadOnlyCollection<string> providerKeys,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(unitOfWork);
        Argument.IsNotNullOrWhiteSpace(providerName);
        Argument.IsPortableKey(providerName);
        Argument.IsNotNull(providerKeys);

        foreach (var providerKey in providerKeys)
        {
            Argument.IsNotNullOrEmpty(providerKey, paramName: nameof(providerKeys));
            Argument.IsPortableKey(providerKey, paramName: nameof(providerKeys));
        }

        if (providerKeys.Count == 0)
        {
            UnitOfWorkEnlistment.RequireActive(unitOfWork, "enlisted permission delete");

            return;
        }

        var provider = _FindProviderOrDefault(providerName);

        var removedByKey = provider is null
            ? await grantStore
                .DeleteEnlistedAsync(unitOfWork, providerName, providerKeys, cancellationToken)
                .ConfigureAwait(false)
            : await _Enlistable(provider)
                .DeleteAllEnlistedAsync(unitOfWork, providerKeys, cancellationToken)
                .ConfigureAwait(false);

        _PublishChangedBatchAfterCommit(unitOfWork, removedByKey, providerName);
    }

    /// <inheritdoc/>
    public async Task DeleteByProviderKeyPrefixAsync(
        IUnitOfWork unitOfWork,
        string providerName,
        string providerKeyPrefix,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(unitOfWork);
        Argument.IsNotNullOrWhiteSpace(providerName);
        Argument.IsPortableKey(providerName);
        Argument.IsNotNullOrWhiteSpace(providerKeyPrefix);
        Argument.IsPortableKey(providerKeyPrefix);

        var provider = _FindProviderOrDefault(providerName);

        var removedByKey = provider is null
            ? await grantStore
                .DeleteByProviderKeyPrefixEnlistedAsync(unitOfWork, providerName, providerKeyPrefix, cancellationToken)
                .ConfigureAwait(false)
            : await _Enlistable(provider)
                .DeleteByProviderKeyPrefixEnlistedAsync(unitOfWork, providerKeyPrefix, cancellationToken)
                .ConfigureAwait(false);

        _PublishChangedBatchAfterCommit(unitOfWork, removedByKey, providerName);
    }

    private static string[] _Names(IReadOnlyCollection<Permission> permissions)
    {
        return [.. Argument.HasNoNulls(permissions).Select(permission => permission.Name)];
    }

    private async Task<(IPermissionGrantProvider Provider, PermissionDefinition Permission)> _ResolveAsync(
        string permissionName,
        string providerName,
        CancellationToken cancellationToken
    )
    {
        var permission = await definitionManager.FindAsync(permissionName, cancellationToken).ConfigureAwait(false)
            ?? throw errorsDescriptor.PermissionIsNotDefined(permissionName);

        _EnsureWritable(permission, providerName);

        return (_FindProvider(providerName), permission);
    }

    private async Task<(IPermissionGrantProvider Provider, List<PermissionDefinition> Permissions)> _ResolveAsync(
        IReadOnlyCollection<string> permissionNames,
        string providerName,
        CancellationToken cancellationToken
    )
    {
        var allDefinitions = await definitionManager.GetPermissionsAsync(cancellationToken).ConfigureAwait(false);

        var definedPermissions = allDefinitions
            .Where(x => permissionNames.Contains(x.Name, StringComparer.Ordinal))
            .ToList();

        var undefinedPermissions = permissionNames
            .Except(definedPermissions.Select(x => x.Name), StringComparer.Ordinal)
            .ToList();

        if (undefinedPermissions.Count != 0)
        {
            // Maybe they removed from dynamic permission definition store
            throw errorsDescriptor.SomePermissionsAreNotDefined(undefinedPermissions);
        }

        _EnsureWritable(definedPermissions, providerName);

        return (_FindProvider(providerName), definedPermissions);
    }

    /// <summary>
    /// Checks an unset: a name no longer defined passes, so an application can remove the grant of a permission it
    /// retired, while a defined one keeps the checks a write has. The provider must still be registered.
    /// </summary>
    private async Task<IPermissionGrantProvider> _EnsureUnsettableAsync(
        string[] permissionNames,
        string providerName,
        string providerKey,
        CancellationToken cancellationToken
    )
    {
        // Checked here because the provider that receives them may be the application's own.
        Argument.IsNotNullOrEmpty(permissionNames);
        Argument.IsNotNullOrEmpty(providerName);
        Argument.IsPortableKey(providerName);
        Argument.IsNotNullOrEmpty(providerKey);
        Argument.IsPortableKey(providerKey);

        foreach (var permissionName in permissionNames)
        {
            Argument.IsNotNullOrEmpty(permissionName, paramName: nameof(permissionNames));
            Argument.IsPortableKey(permissionName, paramName: nameof(permissionNames));
        }

        if (permissionNames.Length == 1)
        {
            var permission = await definitionManager
                .FindAsync(permissionNames[0], cancellationToken)
                .ConfigureAwait(false);

            if (permission is not null)
            {
                _EnsureWritable(permission, providerName);
            }
        }
        else
        {
            var allDefinitions = await definitionManager.GetPermissionsAsync(cancellationToken).ConfigureAwait(false);

            var definedPermissions = allDefinitions
                .Where(x => permissionNames.Contains(x.Name, StringComparer.Ordinal))
                .ToList();

            _EnsureWritable(definedPermissions, providerName);
        }

        return _FindProvider(providerName);
    }

    private void _EnsureWritable(PermissionDefinition permission, string providerName)
    {
        if (!permission.IsEnabled)
        {
            throw errorsDescriptor.PermissionDisabled(permission.Name);
        }

        if (permission.Providers.Count != 0 && !permission.Providers.Contains(providerName, StringComparer.Ordinal))
        {
            throw errorsDescriptor.PermissionProviderNotDefined(permission.Name, providerName);
        }
    }

    private void _EnsureWritable(List<PermissionDefinition> definedPermissions, string providerName)
    {
        var disabledPermissions = definedPermissions.Where(x => !x.IsEnabled).Select(x => x.Name).ToList();

        if (disabledPermissions.Count != 0)
        {
            throw errorsDescriptor.SomePermissionsAreDisabled(disabledPermissions);
        }

        var notDefinedProviderPermissions = definedPermissions
            .Where(x => x.Providers.Count != 0 && !x.Providers.Contains(providerName, StringComparer.Ordinal))
            .Select(x => x.Name)
            .ToList();

        if (notDefinedProviderPermissions.Count != 0)
        {
            throw errorsDescriptor.ProviderNotDefinedForSomePermissions(notDefinedProviderPermissions, providerName);
        }
    }

    private IPermissionGrantProvider _FindProvider(string providerName)
    {
        return _FindProviderOrDefault(providerName) ?? throw errorsDescriptor.PermissionsProviderNotFound(providerName);
    }

    /// <summary>Returns <paramref name="provider"/> when its writes can join a unit of work, and refuses it otherwise.</summary>
    private static IEnlistablePermissionGrantProvider _Enlistable(IPermissionGrantProvider provider)
    {
        return provider as IEnlistablePermissionGrantProvider
            ?? throw new NotSupportedException(
                $"The permission grant provider '{provider.Name}' cannot write inside a unit of work. Write through the "
                    + $"injected IPermissionManager, or implement {nameof(IEnlistablePermissionGrantProvider)}."
            );
    }

    /// <summary>
    /// The provider a delete goes through, or <see langword="null"/> when none owns the name any more. The caller then
    /// deletes from the grant store, which is the only way to remove what a retired provider left there.
    /// </summary>
    private IPermissionGrantProvider? _FindProviderOrDefault(string providerName)
    {
        return grantProviderManager.ValueProviders.FirstOrDefault(m =>
            string.Equals(m.Name, providerName, StringComparison.Ordinal)
        );
    }

    /// <summary>
    /// Announces an enlisted write once its unit commits, so a peer that re-reads on the announcement loads the
    /// committed grant; a rolled-back unit announces nothing. The callback restores the write's tenant, which the
    /// announcement carries and the code completing the unit may no longer hold.
    /// </summary>
    private async Task _PublishChangedBatchAsync(
        IReadOnlyDictionary<string, IReadOnlyList<string>> removedByKey,
        string providerName
    )
    {
        if (bus is null || removedByKey.Count == 0)
        {
            return;
        }

        foreach (var (providerKey, removedNames) in removedByKey)
        {
            await _PublishChangedAsync([.. removedNames], providerName, providerKey).ConfigureAwait(false);
        }
    }

    private void _PublishChangedBatchAfterCommit(
        IUnitOfWork unitOfWork,
        IReadOnlyDictionary<string, IReadOnlyList<string>> removedByKey,
        string providerName
    )
    {
        if (bus is null || removedByKey.Count == 0)
        {
            return;
        }

        var tenantId = currentTenant.Id;
        var tenantName = currentTenant.Name;

        unitOfWork.OnCompleted(async () =>
        {
            using (currentTenant.Change(tenantId, tenantName))
            {
                await _PublishChangedBatchAsync(removedByKey, providerName).ConfigureAwait(false);
            }
        });
    }

    private void _PublishChangedAfterCommit(
        IUnitOfWork unitOfWork,
        string[] permissionNames,
        string providerName,
        string providerKey
    )
    {
        if (bus is null || permissionNames.Length == 0)
        {
            return;
        }

        var tenantId = currentTenant.Id;
        var tenantName = currentTenant.Name;

        unitOfWork.OnCompleted(async () =>
        {
            using (currentTenant.Change(tenantId, tenantName))
            {
                await _PublishChangedAsync(permissionNames, providerName, providerKey).ConfigureAwait(false);
            }
        });
    }

    /// <summary>
    /// Announces a completed write so every instance holding a copy of the grant, this one included, can re-read it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Published after the write commits, never before: a receiver that re-read on an announcement of a write that
    /// then failed would cache the old grant and believe it fresh. An autonomous write has committed in the store's own
    /// context or connection when this runs; an enlisted write publishes from the unit's post-commit callback.
    /// </para>
    /// <para>
    /// Best-effort by design — messaging is optional, and a failed announcement must not fail the write that
    /// already succeeded, so publish failures are logged and swallowed. The cost of a lost message is that a peer
    /// keeps a stale copy until its own refresh, which is the behavior of a deployment with no bus at all.
    /// </para>
    /// </remarks>
    private async Task _PublishChangedAsync(string[] permissionNames, string providerName, string providerKey)
    {
        if (bus is null || permissionNames.Length == 0)
        {
            return;
        }

        var message = new PermissionGrantChangedMessage
        {
            PermissionNames = permissionNames,
            ProviderName = providerName,
            ProviderKey = providerKey,
            OriginHostName = hostIdentity.HostName,
        };

        try
        {
            // The change is committed, so a caller that stops waiting must not keep peers serving the old value.
            await bus.PublishAsync(
                    PermissionTopics.GrantChanged,
                    message,
                    _ChangedPublishOptions,
                    CancellationToken.None
                )
                .ConfigureAwait(false);
        }
#pragma warning disable CA1031 // The commit is durable; a lost announcement is logged, and peers refresh on expiry.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            _logger.LogFailedToPublishPermissionGrantChanged(ex, providerName, providerKey, permissionNames.Length);
        }
    }

    #region Helpers

    /// <summary>Asks every matching provider once, returning the results in provider order.</summary>
    /// <remarks>
    /// The built-in user and role providers only read the singleton grant store, so one cache read answers both. What
    /// it lacks is loaded by its provider, and those loads run together, because the store's cache and repository serve
    /// concurrent callers. Any other provider may share a scoped, single-threaded service, so a chain that has one
    /// keeps the sequential walk.
    /// </remarks>
    private async Task<List<(string ProviderName, MultiplePermissionGrantStatusResult Grants)>> _CheckProvidersAsync(
        List<PermissionDefinition> permissions,
        ICurrentUser currentUser,
        string? providerName,
        CancellationToken cancellationToken
    )
    {
        var providers = new List<(IPermissionGrantProvider Provider, List<PermissionDefinition> Permissions)>();
        var hasRestrictions = permissions.Exists(static permission => permission.Providers.Count != 0);
        var allBuiltIn = true;

        foreach (var provider in grantProviderManager.ValueProviders)
        {
            if (providerName is not null && !string.Equals(provider.Name, providerName, StringComparison.Ordinal))
            {
                continue;
            }

            var allowed = hasRestrictions
                ? permissions.FindAll(permission => _AllowsProvider(permission, provider.Name))
                : permissions;

            if (allowed.Count == 0)
            {
                continue;
            }

            providers.Add((provider, allowed));
            allBuiltIn &= provider is UserPermissionGrantProvider or RolePermissionGrantProvider;
        }

        var results = new List<(string ProviderName, MultiplePermissionGrantStatusResult Grants)>(providers.Count);

        if (allBuiltIn && providers.Count > 1)
        {
            var cached = await _ReadCachedGrantsAsync(providers, currentUser, cancellationToken).ConfigureAwait(false);
            var checks = new Task<MultiplePermissionGrantStatusResult>[providers.Count];

            for (var i = 0; i < providers.Count; i++)
            {
                var (provider, allowed) = providers[i];
                checks[i] = cached?[i] is { } hit
                    ? Task.FromResult(hit)
                    : provider.CheckAsync(allowed, currentUser, cancellationToken);
            }

            var grants = await Task.WhenAll(checks).ConfigureAwait(false);

            for (var i = 0; i < providers.Count; i++)
            {
                results.Add((providers[i].Provider.Name, grants[i]));
            }

            return results;
        }

        foreach (var (provider, allowed) in providers)
        {
            var providerGrants = await provider
                .CheckAsync(allowed, currentUser, cancellationToken)
                .ConfigureAwait(false);

            results.Add((provider.Name, providerGrants));
        }

        return results;
    }

    /// <summary>
    /// Reads the cached grants of the user and of every role in one cache call, indexed like
    /// <paramref name="providers"/>; an element is <see langword="null"/> when its provider must answer itself, and the
    /// whole result is when fewer than two providers read the default store's cache.
    /// </summary>
    /// <remarks>
    /// A cached entry is exactly what the store returns for it, so a provider whose entries are all cached needs no
    /// call. A provider missing any entry is asked for all of them, which also loads the missing ones.
    /// </remarks>
    private static async Task<MultiplePermissionGrantStatusResult?[]?> _ReadCachedGrantsAsync(
        List<(IPermissionGrantProvider Provider, List<PermissionDefinition> Permissions)> providers,
        ICurrentUser currentUser,
        CancellationToken cancellationToken
    )
    {
        PermissionGrantStore? sharedStore = null;
        var providerKeys = new string[providers.Count][];
        var cacheKeys = new List<string>();
        var count = 0;

        for (var i = 0; i < providers.Count; i++)
        {
            var (provider, permissions) = providers[i];
            string[] keys =
                provider is UserPermissionGrantProvider
                    ? currentUser.UserId?.ToString() is { } userId
                        ? [userId]
                        : []
                    : [.. currentUser.Roles];
            providerKeys[i] = keys;

            // A provider with no key to read answers without the store.
            if (keys.Length == 0)
            {
                continue;
            }

            if (
                provider is not StorePermissionGrantProvider { Store: PermissionGrantStore store }
                || (sharedStore is not null && !ReferenceEquals(sharedStore, store))
            )
            {
                return null;
            }

            sharedStore = store;
            count++;

            foreach (var key in keys)
            {
                foreach (var permission in permissions)
                {
                    cacheKeys.Add(PermissionGrantCacheItem.CalculateCacheKey(permission.Name, provider.Name, key));
                }
            }
        }

        if (sharedStore is null || count < 2)
        {
            return null;
        }

        var entries = await sharedStore.GetCachedAsync(cacheKeys, cancellationToken).ConfigureAwait(false);
        var results = new MultiplePermissionGrantStatusResult?[providers.Count];
        var next = 0;

        for (var i = 0; i < providers.Count; i++)
        {
            var (provider, permissions) = providers[i];
            var keys = providerKeys[i];
            var end = next + (keys.Length * permissions.Count);
            var statuses = new List<PermissionGrantStatus>(end - next);

            for (; next < end; next++)
            {
                if (entries.TryGetValue(cacheKeys[next], out var entry) && entry.HasValue)
                {
                    statuses.Add(PermissionGrantStatus.From(entry.Value?.IsGranted));
                }
            }

            if (keys.Length == 0 || statuses.Count != keys.Length * permissions.Count)
            {
                continue;
            }

            var names = permissions.ConvertAll(static permission => permission.Name);
            results[i] =
                provider is UserPermissionGrantProvider
                    ? UserPermissionGrantProvider.ToResult(names, keys[0], statuses)
                    : RolePermissionGrantProvider.Combine(names, keys, statuses);
        }

        return results;
    }

    private static bool _AllowsProvider(PermissionDefinition permission, string providerName) =>
        permission.Providers.Count == 0 || permission.Providers.Contains(providerName, StringComparer.Ordinal);

    private async Task<List<GrantedPermissionResult>> _CoreGetOrDefaultAsync(
        IReadOnlyCollection<PermissionDefinition> permissions,
        ICurrentUser currentUser,
        string? providerName,
        CancellationToken cancellationToken = default
    )
    {
        if (permissions.Count == 0)
        {
            return [];
        }

        // Assume all permissions are not granted
        var result = new List<GrantedPermissionResult>(permissions.Count);
        var checkNeededPermissions = new List<PermissionDefinition>(permissions.Count);

        foreach (var permission in permissions)
        {
            result.Add(new GrantedPermissionResult(permission.Name, isGranted: false));

            if (permission.IsEnabled && (providerName is null || _AllowsProvider(permission, providerName)))
            {
                checkNeededPermissions.Add(permission);
            }
        }

        if (checkNeededPermissions.Count == 0)
        {
            return result;
        }

        // Evaluate each matching provider exactly once - CheckAsync typically fans out to the distributed
        // grant cache (per role for the role provider), so the denial and grant passes below share these
        // results instead of doubling those round-trips per authorization check.
        var providerGrantsList = await _CheckProvidersAsync(
                checkNeededPermissions,
                currentUser,
                providerName,
                cancellationToken
            )
            .ConfigureAwait(false);

        // Looking each permission up in the answers, not the other way round, leaves out the statuses a custom provider
        // returns for names it was not asked about.
        var index = 0;

        foreach (var permission in permissions)
        {
            var decision = result[index++];

            // AWS IAM-style: an explicit denial from any provider overrides every grant, so all of them are asked for a
            // denial before any grant counts.
            if (!permission.IsEnabled || _IsDenied(permission, providerGrantsList))
            {
                continue;
            }

            foreach (var (grantProviderName, providerGrants) in providerGrantsList)
            {
                if (
                    _AllowsProvider(permission, grantProviderName)
                    && providerGrants.Statuses.TryGetValue(permission.Name, out var status)
                    && status.Status is PermissionGrantStatus.Granted
                )
                {
                    decision.IsGranted = true;
                    decision.AddProvider(new GrantPermissionProvider(grantProviderName, status.ProviderKeys));
                }
            }
        }

        return result;
    }

    /// <summary>Whether any provider <paramref name="permission"/> accepts prohibits it.</summary>
    private static bool _IsDenied(
        PermissionDefinition permission,
        List<(string ProviderName, MultiplePermissionGrantStatusResult Grants)> providerGrantsList
    )
    {
        foreach (var (name, providerGrants) in providerGrantsList)
        {
            if (
                _AllowsProvider(permission, name)
                && providerGrants.Statuses.TryGetValue(permission.Name, out var status)
                && status.Status is PermissionGrantStatus.Prohibited
            )
            {
                return true;
            }
        }

        return false;
    }

    #endregion
}

/// <summary>Structured log helpers for <see cref="PermissionManager"/>.</summary>
internal static partial class PermissionManagerLog
{
    [LoggerMessage(
        EventId = 1,
        EventName = "FailedToPublishPermissionGrantChanged",
        Level = LogLevel.Warning,
        Message = "Failed to announce a permission grant change for provider {ProviderName} (key={ProviderKey}, names={NameCount}); the write succeeded and peers keep their copies until they re-read"
    )]
    internal static partial void LogFailedToPublishPermissionGrantChanged(
        this ILogger logger,
        Exception exception,
        string providerName,
        string providerKey,
        int nameCount
    );
}
