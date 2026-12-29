// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;
using Headless.ConfigurationSchema;

namespace Headless.Permissions;

/// <summary>
/// Options that control the permission management subsystem: whether static definitions are synced to the
/// database, whether the dynamic store is active, distributed-lock keys/timeouts, and cache expiry durations.
/// Validated at startup via <c>PermissionManagementOptionsValidator</c>.
/// </summary>
[ConfigurationSchema(SectionPath)]
public sealed class PermissionManagementOptions
{
    /// <summary>The canonical configuration section path for permission management options (<c>Headless:Permissions</c>).</summary>
    public const string SectionPath = "Headless:Permissions";

    /// <summary>
    /// When <see langword="true"/> (the default), the <c>PermissionDefinitions</c> seeder persists the static
    /// permission definitions to the database via <see cref="IDynamicPermissionDefinitionStore.SaveAsync"/> so other
    /// instances can read them through the dynamic store.
    /// </summary>
    public bool SaveStaticPermissionsToDatabase { get; set; } = true;

    /// <summary>
    /// When <see langword="false"/> (the default), all <see cref="IDynamicPermissionDefinitionStore"/>
    /// read operations return empty/null without hitting the database. Set to <see langword="true"/> to enable
    /// DB-backed dynamic permissions.
    /// </summary>
    /// <remarks>
    /// When enabled, the <c>PermissionDefinitions</c> warm-up loads the dynamic definitions after the host starts, and
    /// the host reports not ready until that load succeeds.
    /// </remarks>
    public bool IsDynamicPermissionStoreEnabled { get; set; }

    /// <summary>
    /// Distributed-lock resource key used to serialize cross-application permission stamp and save operations.
    /// Must be unique per deployment environment. Default: <c>permissions:common_update_lock</c>.
    /// </summary>
    public string CrossApplicationsCommonLockKey { get; set; } = "permissions:common_update_lock";

    /// <summary>How long the <see cref="CrossApplicationsCommonLockKey"/> distributed lock is held. Default: 10 minutes.</summary>
    public TimeSpan CrossApplicationsCommonLockExpiration { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>Maximum time to wait when acquiring <see cref="CrossApplicationsCommonLockKey"/>. Default: 5 minutes.</summary>
    public TimeSpan CrossApplicationsCommonLockAcquireTimeout { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>How long the per-application save lock is held, preventing concurrent saves from the same app. Default: 10 minutes.</summary>
    public TimeSpan ApplicationSaveLockExpiration { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>Maximum time to wait when acquiring the per-application save lock. Default: 5 minutes.</summary>
    public TimeSpan ApplicationSaveLockAcquireTimeout { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// How long the SHA-256 hash of the last successfully saved permission set is cached in the distributed cache.
    /// The hash is used to skip no-op saves. Default: 30 days.
    /// </summary>
    public TimeSpan PermissionsHashCacheExpiration { get; set; } = TimeSpan.FromDays(30);

    /// <summary>
    /// How long the cross-application update stamp is kept in the distributed cache before it must be regenerated.
    /// Default: 30 days.
    /// </summary>
    public TimeSpan CommonPermissionsUpdatedStampCacheExpiration { get; set; } = TimeSpan.FromDays(30);

    /// <summary>
    /// Distributed-cache key for the cross-application update stamp. When this stamp changes, each application
    /// instance refreshes its in-memory definition cache on the next read. Default: <c>permissions:updated_local_stamp</c>.
    /// </summary>
    public string CommonPermissionsUpdatedStampCacheKey { get; set; } = "permissions:updated_local_stamp";

    /// <summary>
    /// How long an application instance may serve definitions from its in-memory cache before re-checking the
    /// distributed stamp. Lower values reduce staleness at the cost of more distributed-cache reads.
    /// <see cref="TimeSpan.Zero"/> re-checks the stamp on every read; a negative value is refused at startup.
    /// Default: 30 seconds.
    /// </summary>
    public TimeSpan DynamicDefinitionsMemoryCacheExpiration { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How long a resolved grant status stays in the distributed grant cache before the next check reloads it from
    /// the store. Writes through <see cref="IPermissionManager"/> or <c>unit.Permissions</c> update the affected
    /// entries immediately, while direct <see cref="IPermissionGrantRepository"/> writes bypass the cache; this bounds
    /// staleness for writes that bypass both, and a long-lived consumer that must observe those calls
    /// <see cref="IPermissionGrantStore.RefreshAsync"/>. Default: 5 hours.
    /// </summary>
    public TimeSpan GrantCacheExpiration { get; set; } = TimeSpan.FromHours(5);

    /// <summary>
    /// Optional prefix that marks an authorization policy name as a permission name. When set, only policy names
    /// starting with it (ordinal comparison) resolve to a permission policy, with the prefix stripped before the
    /// lookup, e.g. <c>[Authorize("permission:Orders.Edit")]</c>; unprefixed names are not resolved. When
    /// <see langword="null"/> (the default), any policy name that is a defined permission resolves. Must not be empty
    /// or whitespace when set.
    /// </summary>
    public string? PolicyNamePrefix { get; set; }

    /// <summary>
    /// Optional named cache instance or store role-key used for permission-grant caching.
    /// When <see langword="null"/> or empty, the default registered <c>ICache</c> is used.
    /// </summary>
    public string? PermissionGrantCacheName { get; set; }
}

internal sealed class PermissionManagementOptionsValidator : AbstractValidator<PermissionManagementOptions>
{
    public PermissionManagementOptionsValidator()
    {
        RuleFor(x => x.CrossApplicationsCommonLockKey).NotEmpty();
        RuleFor(x => x.CrossApplicationsCommonLockExpiration).GreaterThan(TimeSpan.Zero);
        RuleFor(x => x.CrossApplicationsCommonLockAcquireTimeout).GreaterThan(TimeSpan.Zero);
        RuleFor(x => x.ApplicationSaveLockExpiration).GreaterThan(TimeSpan.Zero);
        RuleFor(x => x.ApplicationSaveLockAcquireTimeout).GreaterThan(TimeSpan.Zero);
        RuleFor(x => x.PermissionsHashCacheExpiration).GreaterThan(TimeSpan.Zero);
        RuleFor(x => x.CommonPermissionsUpdatedStampCacheExpiration).GreaterThan(TimeSpan.Zero);
        RuleFor(x => x.CommonPermissionsUpdatedStampCacheKey).NotEmpty();
        RuleFor(x => x.DynamicDefinitionsMemoryCacheExpiration).GreaterThanOrEqualTo(TimeSpan.Zero);
        RuleFor(x => x.GrantCacheExpiration).GreaterThan(TimeSpan.Zero);
        RuleFor(x => x.PolicyNamePrefix).NotEmpty().When(x => x.PolicyNamePrefix is not null);
    }
}
