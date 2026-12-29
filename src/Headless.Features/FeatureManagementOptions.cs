// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;
using Headless.ConfigurationSchema;

namespace Headless.Features;

/// <summary>Configuration options for the feature management system.</summary>
/// <remarks>
/// Configure via <c>HeadlessFeaturesSetupBuilder.ConfigureOptions</c>. All properties are validated
/// on startup; an invalid value (for example a zero-length lock expiration) prevents the application from starting.
/// </remarks>
[ConfigurationSchema(SectionPath)]
public sealed class FeatureManagementOptions
{
    /// <summary>The canonical configuration section path for feature management options (<c>Headless:Features</c>).</summary>
    public const string SectionPath = "Headless:Features";

    /// <summary>
    /// When <see langword="true"/>, the <c>FeatureDefinitions</c> seeder persists static feature definitions to the
    /// database so they are available to all application instances via the dynamic store. Default:
    /// <see langword="true"/>.
    /// </summary>
    /// <remarks>
    /// The seeder retries the save up to 10 times with exponential back-off. Set to
    /// <see langword="false"/> when feature definitions are managed exclusively in code and do not need to be
    /// stored in the dynamic store.
    /// </remarks>
    public bool SaveStaticFeaturesToDatabase { get; set; } = true;

    /// <summary>
    /// When <see langword="true"/>, the dynamic store is consulted for feature definitions in addition to the static store,
    /// enabling runtime changes to feature definitions persisted in the database. Default: <see langword="false"/>.
    /// </summary>
    /// <remarks>
    /// Requires a configured storage provider. Dynamic definitions are cached in-process for
    /// <see cref="DynamicDefinitionsMemoryCacheExpiration"/> before the distributed cache stamp is re-checked.
    /// Static definitions always take precedence over dynamic ones with the same name. When enabled, the
    /// <c>FeatureDefinitions</c> warm-up loads the dynamic definitions after the host starts, and the host reports not
    /// ready until that load succeeds.
    /// </remarks>
    public bool IsDynamicFeatureStoreEnabled { get; set; }

    /// <summary>Distributed lock resource key used to coordinate feature definition updates across all application instances. Default: <c>features:common_update_lock</c>.</summary>
    public string CrossApplicationsCommonLockKey { get; set; } = "features:common_update_lock";

    /// <summary>How long the cross-application common lock may be held before it expires. Default: 10 minutes.</summary>
    public TimeSpan CrossApplicationsCommonLockExpiration { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>Maximum time to wait when acquiring the cross-application common lock. Default: 5 minutes.</summary>
    public TimeSpan CrossApplicationsCommonLockAcquireTimeout { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>How long the per-application save lock may be held before it expires. Default: 10 minutes.</summary>
    public TimeSpan ApplicationSaveLockExpiration { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>Maximum time to wait when acquiring the per-application save lock. Default: 5 minutes.</summary>
    public TimeSpan ApplicationSaveLockAcquireTimeout { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>How long the per-application feature hash is cached in the distributed cache. Default: 30 days.</summary>
    public TimeSpan FeaturesHashCacheExpiration { get; set; } = TimeSpan.FromDays(30);

    /// <summary>How long the shared "features updated" stamp is retained in the distributed cache. Default: 30 days.</summary>
    public TimeSpan CommonFeaturesUpdatedStampCacheExpiration { get; set; } = TimeSpan.FromDays(30);

    /// <summary>
    /// Distributed cache key for the shared stamp that signals all instances to refresh their in-process caches.
    /// Default: <c>features:updated_local_stamp</c>.
    /// </summary>
    public string CommonFeaturesUpdatedStampCacheKey { get; set; } = "features:updated_local_stamp";

    /// <summary>
    /// How long dynamic feature definitions are held in the in-process memory cache before the distributed cache stamp
    /// is re-checked. <see cref="TimeSpan.Zero"/> re-checks the stamp on every read; a negative value is refused at
    /// startup. Default: 30 seconds.
    /// </summary>
    public TimeSpan DynamicDefinitionsMemoryCacheExpiration { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Optional named cache instance or store role-key used for feature-value caching.
    /// When <see langword="null"/> or empty, the default registered <c>ICache</c> is used.
    /// </summary>
    public string? FeatureValueCacheName { get; set; }
}

/// <summary>Validates <see cref="FeatureManagementOptions"/> on startup.</summary>
internal sealed class FeatureManagementOptionsValidator : AbstractValidator<FeatureManagementOptions>
{
    public FeatureManagementOptionsValidator()
    {
        RuleFor(x => x.CrossApplicationsCommonLockKey).NotEmpty();
        RuleFor(x => x.CrossApplicationsCommonLockExpiration).GreaterThan(TimeSpan.Zero);
        RuleFor(x => x.CrossApplicationsCommonLockAcquireTimeout).GreaterThan(TimeSpan.Zero);
        RuleFor(x => x.ApplicationSaveLockExpiration).GreaterThan(TimeSpan.Zero);
        RuleFor(x => x.ApplicationSaveLockAcquireTimeout).GreaterThan(TimeSpan.Zero);
        RuleFor(x => x.FeaturesHashCacheExpiration).GreaterThan(TimeSpan.Zero);
        RuleFor(x => x.CommonFeaturesUpdatedStampCacheExpiration).GreaterThan(TimeSpan.Zero);
        RuleFor(x => x.CommonFeaturesUpdatedStampCacheKey).NotEmpty();
        RuleFor(x => x.DynamicDefinitionsMemoryCacheExpiration).GreaterThanOrEqualTo(TimeSpan.Zero);
        RuleFor(x => x.FeatureValueCacheName).NotEmpty().When(x => !string.IsNullOrEmpty(x.FeatureValueCacheName));
    }
}
