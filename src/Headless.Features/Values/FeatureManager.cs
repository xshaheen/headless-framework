// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using Headless.Caching;
using Headless.Checks;
using Headless.Context;
using Headless.Features.Resources;
using Headless.Messaging;
using Headless.MultiTenancy;
using Headless.Primitives;
using Headless.Serializer;
using Headless.UnitOfWork;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Headless.Features;

/// <summary>
/// Default implementation of <see cref="IFeatureManager"/> that walks the registered provider chain to resolve and
/// mutate feature values. Also backs <c>unit.Features</c> (<see cref="IUnitOfWorkFeatures"/>), whose writes run inside
/// the caller's unit of work.
/// </summary>
internal sealed class FeatureManager(
    IFeatureDefinitionManager definitionManager,
    IFeatureValueStore valueStore,
    IFeatureValueProviderManager valueProviderManager,
    IFeatureErrorsDescriptor errorsDescriptor,
    IHostIdentityAccessor hostIdentity,
    ICurrentTenant currentTenant,
    IBus? bus = null,
    ILogger<FeatureManager>? logger = null
) : IFeatureManager, IUnitOfWorkFeatures, IStorageJsonOptionsSource
{
    /// <inheritdoc/>
    public JsonSerializerOptions StorageJsonOptions { get; init; } = JsonConstants.DefaultStorageJsonOptions;

    // A system message: a change made from host scope carries no tenant, and its announcement must still reach peers
    // when the host requires a tenant on every publish.
    private static readonly PublishOptions _ChangedPublishOptions = new() { IsSystemMessage = true };

    private readonly ILogger _logger = logger ?? NullLogger<FeatureManager>.Instance;

    /// <inheritdoc/>
    /// <exception cref="ArgumentNullException"><paramref name="feature"/> is <see langword="null"/>. Also thrown for <paramref name="providerName"/> when <paramref name="fallback"/> is <see langword="false"/>.</exception>
    /// <exception cref="Headless.Primitives.ConflictException">The feature is not defined.</exception>
    public async Task<FeatureValue> GetValueAsync(
        Feature feature,
        string? providerName = null,
        string? providerKey = null,
        bool fallback = true,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(feature);

        if (!fallback)
        {
            Argument.IsNotNull(providerName);
        }

        await using (
            await _EnterProviderContextAsync(providerName, providerKey, fallback, cancellationToken)
                .ConfigureAwait(false)
        )
        {
            return await _CoreGetOrDefaultAsync(feature.Name, providerName, providerKey, fallback, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    /// <inheritdoc/>
    public async Task<Dictionary<string, FeatureValue>> GetAllAsync(
        IReadOnlyCollection<Feature> features,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(features);

        if (features.Count == 0)
        {
            return [with(StringComparer.Ordinal)];
        }

        // Matching against an ordinal set keeps the definition filter linear and folds duplicate names.
        var requestedNames = Argument.HasNoNulls(features).Select(x => x.Name).ToHashSet(StringComparer.Ordinal);
        var result = new Dictionary<string, FeatureValue>(requestedNames.Count, StringComparer.Ordinal);

        // One definition read for the whole set instead of a FindAsync per name.
        var definitions = await definitionManager.GetFeaturesAsync(cancellationToken).ConfigureAwait(false);
        var providers = valueProviderManager.ValueProviders;

        // Each provider is asked once with the whole pending batch instead of once per definition: every
        // built-in provider resolves a batch read in one cache round-trip, so the previous per-definition
        // walk cost one round-trip per feature per provider. Providers are ordered highest priority first,
        // so the first non-null value wins and lower providers are asked only about the still-unresolved names.
        var pending = definitions.Where(d => requestedNames.Contains(d.Name)).ToList();
        var processedNames = new HashSet<string>(StringComparer.Ordinal);
        var chain = providers.ToArray();
        var cached = await _ReadCachedChainAsync(
                chain,
                pending,
                providerName: null,
                providerKey: null,
                cancellationToken
            )
            .ConfigureAwait(false);

        for (var i = 0; i < chain.Length; i++)
        {
            var provider = chain[i];

            if (processedNames.Count >= pending.Count)
            {
                break;
            }

            // A feature restricted to other providers never reads a value this provider holds.
            var pendingForProvider = pending
                .Where(d => !processedNames.Contains(d.Name) && _AllowsProvider(d, provider.Name))
                .ToArray();

            if (pendingForProvider.Length == 0)
            {
                continue;
            }

            var values = _TryAnswerFromCache(cached?[i]?.Entries, pendingForProvider)
                ?? await provider
                    .GetAllAsync(pendingForProvider, cached?[i]?.Key, cancellationToken)
                    .ConfigureAwait(false);

            foreach (var value in values)
            {
                // The first non-null value wins; a later value for an already-resolved name is ignored.
                if (value.Value is null || !processedNames.Add(value.Name))
                {
                    continue;
                }

                result[value.Name] = new(value.Name, value.Value, new(provider.Name, Key: null));
            }
        }

        // Every requested name that no provider resolved still appears, with a null value — the same
        // shape GetAsync(name) returns for a feature with no value anywhere in the chain.
        foreach (var definition in pending)
        {
            if (!processedNames.Contains(definition.Name))
            {
                result[definition.Name] = new(definition.Name, Value: null, Provider: null);
            }
        }

        return result;
    }

    /// <inheritdoc/>
    /// <exception cref="ArgumentNullException"><paramref name="providerName"/> is <see langword="null"/>.</exception>
    public async Task<IReadOnlyList<FeatureValue>> GetAllAsync(
        string providerName,
        string? providerKey = null,
        bool fallback = true,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(providerName);

        var definitions = await definitionManager.GetFeaturesAsync(cancellationToken).ConfigureAwait(false);

        return await _GetAllFromProviderAsync(definitions, providerName, providerKey, fallback, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <exception cref="ArgumentNullException"><paramref name="features"/> or <paramref name="providerName"/> is <see langword="null"/>.</exception>
    public async Task<IReadOnlyList<FeatureValue>> GetAllAsync(
        IReadOnlyCollection<Feature> features,
        string providerName,
        string? providerKey = null,
        bool fallback = true,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(features);
        Argument.IsNotNull(providerName);

        if (features.Count == 0)
        {
            return [];
        }

        var requestedNames = Argument.HasNoNulls(features).Select(x => x.Name).ToHashSet(StringComparer.Ordinal);
        var allDefinitions = await definitionManager.GetFeaturesAsync(cancellationToken).ConfigureAwait(false);
        var definitions = allDefinitions.Where(d => requestedNames.Contains(d.Name)).ToList();

        return await _GetAllFromProviderAsync(definitions, providerName, providerKey, fallback, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<FeatureValue>> _GetAllFromProviderAsync(
        IReadOnlyList<FeatureDefinition> definitions,
        string providerName,
        string? providerKey,
        bool fallback,
        CancellationToken cancellationToken,
        bool enterContext = true
    )
    {
        if (definitions.Count == 0)
        {
            return [];
        }

        var providers = valueProviderManager.ValueProviders.SkipWhile(c =>
            !string.Equals(c.Name, providerName, StringComparison.Ordinal)
        );

        if (!fallback)
        {
            providers = providers.TakeWhile(c => string.Equals(c.Name, providerName, StringComparison.Ordinal));
        }

        var providerList = providers.ToArray();

        if (providerList.Length == 0)
        {
            return [];
        }

        var featureValues = new Dictionary<string, FeatureValue>(StringComparer.Ordinal);

        await using var context = enterContext
            ? await _EnterProviderContextAsync(providerName, providerKey, fallback, cancellationToken)
                .ConfigureAwait(false)
            : DisposableFactory.EmptyAsync;

        // One batch read per provider instead of one read per definition per provider; the head of the
        // chain takes providerKey (SkipWhile guarantees it is the requested provider) and the rest read
        // the provider's default scope, exactly as the per-definition walk did.
        var pending = definitions.ToList();
        var cached = await _ReadCachedChainAsync(providerList, pending, providerName, providerKey, cancellationToken)
            .ConfigureAwait(false);

        for (var i = 0; i < providerList.Length; i++)
        {
            var provider = providerList[i];

            if (pending.Count == 0)
            {
                break;
            }

            var pk = string.Equals(provider.Name, providerName, StringComparison.Ordinal) ? providerKey : null;
            var allowed = pending.FindAll(definition => _AllowsProvider(definition, provider.Name));

            if (allowed.Count == 0)
            {
                continue;
            }

            var allowedArray = allowed.ToArray();
            var values = _TryAnswerFromCache(cached?[i]?.Entries, allowedArray)
                ?? await provider
                    .GetAllAsync(allowedArray, cached?[i]?.Key ?? pk, cancellationToken)
                    .ConfigureAwait(false);
            var resolved = _ToResolvedValues(values);

            if (resolved.Count == 0)
            {
                continue;
            }

            var stillPending = new List<FeatureDefinition>(pending.Count);

            foreach (var definition in pending)
            {
                if (_AllowsProvider(definition, provider.Name) && resolved.TryGetValue(definition.Name, out var value))
                {
                    featureValues[definition.Name] = new(definition.Name, value, new(provider.Name, pk));
                }
                else
                {
                    stillPending.Add(definition);
                }
            }

            pending = stillPending;
        }

        // Emit in definition order: the previous per-definition loop populated the dictionary that way.
        var orderedValues = new List<FeatureValue>(featureValues.Count);

        foreach (var definition in definitions)
        {
            if (featureValues.TryGetValue(definition.Name, out var featureValue))
            {
                orderedValues.Add(featureValue);
            }
        }

        return [.. orderedValues];
    }

    /// <summary>Whether <paramref name="feature"/> may be read or written through the provider named <paramref name="providerName"/>; an empty list allows every provider.</summary>
    private static bool _AllowsProvider(FeatureDefinition feature, string providerName)
    {
        return feature.Providers.Count == 0 || feature.Providers.Contains(providerName, StringComparer.Ordinal);
    }

    /// <summary>Indexes the values a provider actually stored; a <see langword="null"/> value means "not set here".</summary>
    private static Dictionary<string, string> _ToResolvedValues(List<FeatureValue> providerValues)
    {
        var resolved = new Dictionary<string, string>(providerValues.Count, StringComparer.Ordinal);

        foreach (var providerValue in providerValues)
        {
            if (providerValue.Value is not null)
            {
                resolved[providerValue.Name] = providerValue.Value;
            }
        }

        return resolved;
    }

    /// <inheritdoc/>
    /// <exception cref="ArgumentNullException"><paramref name="values"/> or <paramref name="providerName"/> is <see langword="null"/>.</exception>
    /// <exception cref="Headless.Primitives.ConflictException">A feature in <paramref name="values"/> is not defined (<c>g:feature_not_defined</c>), the provider named <paramref name="providerName"/> is not registered (<c>g:feature_provider_not_found</c>), the provider is read-only (<c>g:feature_provider_readonly</c>), or the feature's <c>Providers</c> list excludes the provider (<c>g:feature_provider_not_allowed</c>).</exception>
    public Task SetAndCommitAsync(
        IReadOnlyDictionary<string, string?> values,
        string providerName,
        string? providerKey,
        CancellationToken cancellationToken = default
    )
    {
        return _SetCoreAsync(
            unitOfWork: null,
            values,
            providerName,
            providerKey,
            expectedVersion: null,
            cancellationToken
        );
    }

    /// <inheritdoc/>
    public async Task<VersionedFeatureValues> GetVersionedAsync(
        IReadOnlyCollection<Feature> features,
        string providerName,
        string? providerKey = null,
        bool fallback = false,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNullOrEmpty(features);
        Argument.IsNotNull(providerName);

        var definitions = new List<FeatureDefinition>(features.Count);

        // Ordinal, like the version: a duplicate in any other comparison is a different feature.
        foreach (var name in Argument.HasNoNulls(features).Select(x => x.Name).Distinct(StringComparer.Ordinal))
        {
            definitions.Add(await _FindWritableAsync(name, providerName, cancellationToken).ConfigureAwait(false));
        }

        var providers = _ProvidersFrom(providerName);
        var provider = _VersionedProvider(providerName, _WriteProviders(providerName, providers));
        var stored = await provider
            .GetAllVersionedAsync(definitions, providerKey, cancellationToken)
            .ConfigureAwait(false);
        var storedByName = new Dictionary<string, string?>(stored.Values.Count, StringComparer.Ordinal);

        foreach (var storedValue in stored.Values)
        {
            storedByName[storedValue.Name] = storedValue.Value;
        }

        var resolved = new Dictionary<string, FeatureValue>(definitions.Count, StringComparer.Ordinal);
        var inheriting = new List<FeatureDefinition>();

        foreach (var feature in definitions)
        {
            if (storedByName.GetValueOrDefault(feature.Name) is { } storedValue)
            {
                resolved[feature.Name] = new(feature.Name, storedValue, new(providerName, providerKey));
            }
            else if (fallback)
            {
                inheriting.Add(feature);
            }
        }

        var nextProvider = providers.Find(p => !string.Equals(p.Name, providerName, StringComparison.Ordinal));

        // An absent value shows what the scope inherits, the value it would get if it kept storing none, read in the
        // scope's own context (for a tenant, its edition). The version covers only what this scope stores, the part a
        // versioned write replaces.
        if (inheriting.Count != 0 && nextProvider is not null)
        {
            await using (
                await providers[0]
                    .HandleContextAsync(providerName, providerKey, cancellationToken)
                    .ConfigureAwait(false)
            )
            {
                var inherited = await _GetAllFromProviderAsync(
                        inheriting,
                        nextProvider.Name,
                        providerKey: null,
                        fallback: true,
                        cancellationToken,
                        enterContext: false
                    )
                    .ConfigureAwait(false);

                foreach (var value in inherited)
                {
                    resolved[value.Name] = value;
                }
            }
        }

        var values = definitions.ConvertAll(feature =>
            resolved.TryGetValue(feature.Name, out var value) ? value : new FeatureValue(feature.Name, Value: null)
        );

        return new VersionedFeatureValues(values, stored.Version);
    }

    /// <inheritdoc/>
    public Task<string> SetVersionedAndCommitAsync(
        IReadOnlyDictionary<string, string?> values,
        string providerName,
        string? providerKey,
        string expectedVersion,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNullOrEmpty(values);
        Argument.IsNotNullOrWhiteSpace(expectedVersion);

        return _SetCoreAsync(unitOfWork: null, values, providerName, providerKey, expectedVersion, cancellationToken);
    }

    /// <summary>Returns the definition of <paramref name="name"/> when it may be written through the provider.</summary>
    private async Task<FeatureDefinition> _FindWritableAsync(
        string name,
        string providerName,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(name);

        var feature = await definitionManager.FindAsync(name, cancellationToken).ConfigureAwait(false)
            ?? throw errorsDescriptor.FeatureIsNotDefined(name);

        // A feature that names its providers (for example only "Edition") must not take a value from another one: a
        // tenant value would otherwise override what the plan grants.
        if (!_AllowsProvider(feature, providerName))
        {
            throw errorsDescriptor.ProviderNotAllowed(name, providerName);
        }

        return feature;
    }

    /// <summary>Returns the provider chain from the first provider named <paramref name="providerName"/>.</summary>
    private List<IFeatureValueReadProvider> _ProvidersFrom(string providerName)
    {
        var providers = valueProviderManager
            .ValueProviders.SkipWhile(p => !string.Equals(p.Name, providerName, StringComparison.Ordinal))
            .ToList();

        return providers.Count == 0 ? throw errorsDescriptor.ProviderNotFound(providerName) : providers;
    }

    /// <summary>Returns every provider registered under <paramref name="providerName"/>, all of which must be writable.</summary>
    private List<IFeatureValueProvider> _WriteProviders(string providerName, List<IFeatureValueReadProvider> providers)
    {
        var writeProviders = new List<IFeatureValueProvider>();

        foreach (
            var provider in providers.TakeWhile(p => string.Equals(p.Name, providerName, StringComparison.Ordinal))
        )
        {
            // Rejected before anything is written: a read-only provider found half-way through the write loop would
            // otherwise leave the providers ahead of it already written.
            writeProviders.Add(
                provider as IFeatureValueProvider ?? throw errorsDescriptor.ProviderIsReadonly(providerName)
            );
        }

        return writeProviders;
    }

    /// <summary>Returns <paramref name="provider"/> when its writes can join a unit of work, and refuses it otherwise.</summary>
    private static IEnlistableFeatureValueProvider _Enlistable(IFeatureValueProvider provider)
    {
        return provider as IEnlistableFeatureValueProvider
            ?? throw new NotSupportedException(
                $"The feature value provider '{provider.Name}' cannot write inside a unit of work. Write through the "
                    + $"injected IFeatureManager, or implement {nameof(IEnlistableFeatureValueProvider)}."
            );
    }

    /// <summary>The one provider a versioned group belongs to: a version covers one store, never several.</summary>
    private static IFeatureValueProvider _VersionedProvider(
        string providerName,
        List<IFeatureValueProvider> writeProviders
    )
    {
        return writeProviders is [var provider]
            ? provider
            : throw new NotSupportedException(
                $"{writeProviders.Count} feature value providers are registered under the name '{providerName}'. "
                    + "A versioned read or write needs exactly one."
            );
    }

    /// <inheritdoc/>
    public Task SetAsync(
        IUnitOfWork unitOfWork,
        IReadOnlyDictionary<string, string?> values,
        string providerName,
        string? providerKey,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(unitOfWork);

        return _SetCoreAsync(unitOfWork, values, providerName, providerKey, expectedVersion: null, cancellationToken);
    }

    /// <inheritdoc/>
    public Task<string> SetVersionedAsync(
        IUnitOfWork unitOfWork,
        IReadOnlyDictionary<string, string?> values,
        string providerName,
        string? providerKey,
        string expectedVersion,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(unitOfWork);
        Argument.IsNotNullOrEmpty(values);
        Argument.IsNotNullOrWhiteSpace(expectedVersion);

        return _SetCoreAsync(unitOfWork, values, providerName, providerKey, expectedVersion, cancellationToken);
    }

    /// <summary>
    /// Validates every feature and the provider, and writes the values as given through each provider registered under
    /// <paramref name="providerName"/>. With a unit, the writes run inside its transaction and the change is announced
    /// after it commits. With <paramref name="expectedVersion"/>, the one provider writes only while the group still has
    /// that version.
    /// </summary>
    private async Task<string> _SetCoreAsync(
        IUnitOfWork? unitOfWork,
        IReadOnlyDictionary<string, string?> values,
        string providerName,
        string? providerKey,
        string? expectedVersion,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(values);
        Argument.IsNotNull(providerName);

        if (values.Count == 0)
        {
            if (unitOfWork is not null)
            {
                UnitOfWorkEnlistment.RequireActive(unitOfWork, "enlisted feature write");
            }

            return string.Empty;
        }

        var writes = new List<KeyValuePair<FeatureDefinition, string?>>(values.Count);

        foreach (var (name, value) in values)
        {
            var feature = await _FindWritableAsync(name, providerName, cancellationToken).ConfigureAwait(false);
            writes.Add(new(feature, value));
        }

        var providers = _ProvidersFrom(providerName);

        // A list for the case of more than one provider registered under the same name.
        var writeProviders = _WriteProviders(providerName, providers);

        if (expectedVersion is not null)
        {
            writeProviders = [_VersionedProvider(providerName, writeProviders)];
        }

        if (unitOfWork is not null)
        {
            // Refused before anything is written, so a provider that cannot enlist leaves none ahead of it written.
            writeProviders.ForEach(static provider => _Enlistable(provider));
        }

        var committedVersion = string.Empty;
        var publishedKeys = new List<string?>(writeProviders.Count);

        foreach (var provider in writeProviders)
        {
            var capturedKey = new CapturedFeatureProviderKey();

            using (CapturedFeatureProviderKey.CaptureInto(capturedKey))
            {
                if (expectedVersion is not null)
                {
                    try
                    {
                        committedVersion = unitOfWork is null
                            ? await provider
                                .SetAllVersionedAsync(writes, providerKey, expectedVersion, cancellationToken)
                                .ConfigureAwait(false)
                            : await _Enlistable(provider)
                                .SetAllVersionedEnlistedAsync(
                                    unitOfWork,
                                    writes,
                                    providerKey,
                                    expectedVersion,
                                    cancellationToken
                                )
                                .ConfigureAwait(false);
                    }
                    catch (DBConcurrencyException exception)
                    {
                        throw new VersionMismatchException(
                            errorsDescriptor.VersionMismatch(providerName),
                            innerException: exception
                        );
                    }
                }
                else if (unitOfWork is null)
                {
                    await provider.SetAllAsync(writes, providerKey, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    await _Enlistable(provider)
                        .SetAllEnlistedAsync(unitOfWork, writes, providerKey, cancellationToken)
                        .ConfigureAwait(false);
                }
            }

            var effectiveKey = await _ResolveEffectiveKeyAsync(provider, providerKey, capturedKey, cancellationToken)
                .ConfigureAwait(false);
            _AddDistinctKey(publishedKeys, effectiveKey);
        }

        var featureNames = values.Keys.ToArray();

        if (unitOfWork is null)
        {
            foreach (var publishedKey in publishedKeys)
            {
                await _PublishChangedAsync(featureNames, providerName, publishedKey).ConfigureAwait(false);
            }
        }
        else
        {
            _PublishChangedAfterCommit(unitOfWork, featureNames, providerName, publishedKeys);
        }

        return committedVersion;
    }

    /// <summary>
    /// Enters the context of the provider a read names with an explicit key (for the Tenant provider, that tenant),
    /// so the fallback providers below it resolve against that scope rather than the caller's.
    /// </summary>
    /// <remarks>
    /// Not an <see langword="async"/> method: a provider switches ambient (async-local) state synchronously, and an
    /// async method would discard that switch when it returns.
    /// </remarks>
    private Task<IAsyncDisposable> _EnterProviderContextAsync(
        string? providerName,
        string? providerKey,
        bool fallback,
        CancellationToken cancellationToken
    )
    {
        if (!fallback || providerName is null || providerKey is null)
        {
            return Task.FromResult(DisposableFactory.EmptyAsync);
        }

        var provider = valueProviderManager.ValueProviders.FirstOrDefault(p =>
            string.Equals(p.Name, providerName, StringComparison.Ordinal)
        );

        return provider is null
            ? Task.FromResult(DisposableFactory.EmptyAsync)
            : provider.HandleContextAsync(providerName, providerKey, cancellationToken);
    }

    /// <inheritdoc/>
    public async Task DeleteAndCommitAsync(
        string providerName,
        string providerKey,
        CancellationToken cancellationToken = default
    )
    {
        // The Tenant and Edition providers read a null key as the ambient tenant or edition, which the caller never named.
        Argument.IsNotNull(providerName);
        Argument.IsPortableKey(providerName);
        Argument.IsNotNull(providerKey);
        Argument.IsPortableKey(providerKey);

        var providers = _ProvidersNamed(providerName);
        var removedGroups = new CommittedFeatureDeleteGroups();

        try
        {
            if (providers.Count == 0)
            {
                var removedNames = new HashSet<string>(StringComparer.Ordinal);

                try
                {
                    using var committedDeletes = CommittedFeatureDeletes.CollectInto(removedNames);

                    // No provider owns the name any more. The store still holds what a retired provider wrote, and
                    // this is the only call that can remove it.
                    removedNames.UnionWith(
                        await valueStore.DeleteAsync(providerName, providerKey, cancellationToken).ConfigureAwait(false)
                    );
                }
                finally
                {
                    if (removedNames.Count > 0)
                    {
                        removedGroups.Add(providerKey, removedNames);
                    }
                }
            }

            foreach (var provider in providers.OfType<IFeatureValueProvider>())
            {
                var removedNames = new HashSet<string>(StringComparer.Ordinal);
                var capturedKey = new CapturedFeatureProviderKey();
                var recorded = false;

                try
                {
                    using (CommittedFeatureDeletes.CollectInto(removedNames))
                    using (CapturedFeatureProviderKey.CaptureInto(capturedKey))
                    {
                        removedNames.UnionWith(
                            await provider.DeleteAllAsync(providerKey, cancellationToken).ConfigureAwait(false)
                        );
                    }

                    if (removedNames.Count > 0)
                    {
                        var effectiveKey = await _ResolveEffectiveKeyAsync(
                                provider,
                                providerKey,
                                capturedKey,
                                cancellationToken
                            )
                            .ConfigureAwait(false);
                        removedGroups.Add(effectiveKey, removedNames);
                        recorded = true;
                    }
                }
                finally
                {
                    if (!recorded && removedNames.Count > 0)
                    {
                        removedGroups.Add(capturedKey.HasValue ? capturedKey.Value : providerKey, removedNames);
                    }
                }
            }
        }
        finally
        {
            // Also when a delete threw: the rows removed before the fault are gone, and a peer still holds their
            // values. Every removed name rather than a wildcard: a receiver should be able to match on the names it
            // holds without knowing what else this provider scope contained.
            await _PublishChangedBatchAsync(removedGroups, providerName).ConfigureAwait(false);
        }
    }

    /// <inheritdoc/>
    public async Task DeleteAndCommitAsync(
        string providerName,
        IReadOnlyCollection<string> providerKeys,
        CancellationToken cancellationToken = default
    )
    {
        FeatureValueScopeValidation.ValidateProviderKeysScope(providerName, providerKeys);

        if (providerKeys.Count == 0)
        {
            return;
        }

        var providers = _ProvidersNamed(providerName);
        var removedGroups = new CommittedFeatureDeleteGroups();

        try
        {
            using var committedDeletes = CommittedFeatureDeletes.CollectGroupedInto(removedGroups);

            if (providers.Count == 0)
            {
                removedGroups.AddRange(
                    await valueStore.DeleteAsync(providerName, providerKeys, cancellationToken).ConfigureAwait(false)
                );
            }

            foreach (var provider in providers.OfType<IFeatureValueProvider>())
            {
                removedGroups.AddRange(
                    await provider.DeleteAllAsync(providerKeys, cancellationToken).ConfigureAwait(false)
                );
            }
        }
        finally
        {
            await _PublishChangedBatchAsync(removedGroups, providerName).ConfigureAwait(false);
        }
    }

    /// <inheritdoc/>
    public async Task DeleteByProviderKeyPrefixAndCommitAsync(
        string providerName,
        string providerKeyPrefix,
        CancellationToken cancellationToken = default
    )
    {
        FeatureValueScopeValidation.ValidatePrefixScope(providerName, providerKeyPrefix);
        FeatureValueScopeValidation.EnsurePrefixDeleteAllowed(providerName);

        var providers = _ProvidersNamed(providerName);
        var removedGroups = new CommittedFeatureDeleteGroups();

        try
        {
            using var committedDeletes = CommittedFeatureDeletes.CollectGroupedInto(removedGroups);

            if (providers.Count == 0)
            {
                removedGroups.AddRange(
                    await valueStore
                        .DeleteByProviderKeyPrefixAsync(providerName, providerKeyPrefix, cancellationToken)
                        .ConfigureAwait(false)
                );
            }

            foreach (var provider in providers.OfType<IFeatureValueProvider>())
            {
                removedGroups.AddRange(
                    await provider
                        .DeleteByProviderKeyPrefixAsync(providerKeyPrefix, cancellationToken)
                        .ConfigureAwait(false)
                );
            }
        }
        finally
        {
            await _PublishChangedBatchAsync(removedGroups, providerName).ConfigureAwait(false);
        }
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

        // The Tenant and Edition providers read a null key as the ambient tenant or edition, which the caller never named.
        Argument.IsNotNull(providerName);
        Argument.IsPortableKey(providerName);
        Argument.IsNotNull(providerKey);
        Argument.IsPortableKey(providerKey);

        var providers = _ProvidersNamed(providerName);
        var removedGroups = new CommittedFeatureDeleteGroups();

        if (providers.Count == 0)
        {
            var removedNames = await valueStore
                .DeleteEnlistedAsync(unitOfWork, providerName, providerKey, cancellationToken)
                .ConfigureAwait(false);

            if (removedNames.Count > 0)
            {
                removedGroups.Add(providerKey, removedNames);
            }
        }
        else
        {
            // Resolved before the first delete, so a provider that cannot enlist leaves none ahead of it deleted.
            var enlistable = providers.OfType<IFeatureValueProvider>().Select(_Enlistable).ToList();

            if (enlistable.Count == 0)
            {
                UnitOfWorkEnlistment.RequireActive(unitOfWork, "enlisted feature delete");
            }

            foreach (var provider in enlistable)
            {
                var capturedKey = new CapturedFeatureProviderKey();
                IReadOnlyList<string> removedNames;

                using (CapturedFeatureProviderKey.CaptureInto(capturedKey))
                {
                    removedNames = await provider
                        .DeleteAllEnlistedAsync(unitOfWork, providerKey, cancellationToken)
                        .ConfigureAwait(false);
                }

                if (removedNames.Count > 0)
                {
                    var effectiveKey = await _ResolveEffectiveKeyAsync(
                            provider,
                            providerKey,
                            capturedKey,
                            cancellationToken
                        )
                        .ConfigureAwait(false);
                    removedGroups.Add(effectiveKey, removedNames);
                }
            }
        }

        _PublishChangedBatchAfterCommit(unitOfWork, removedGroups, providerName);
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
        FeatureValueScopeValidation.ValidateProviderKeysScope(providerName, providerKeys);

        if (providerKeys.Count == 0)
        {
            UnitOfWorkEnlistment.RequireActive(unitOfWork, "enlisted feature delete");

            return;
        }

        var providers = _ProvidersNamed(providerName);
        var removedGroups = new CommittedFeatureDeleteGroups();

        if (providers.Count == 0)
        {
            removedGroups.AddRange(
                await valueStore
                    .DeleteEnlistedAsync(unitOfWork, providerName, providerKeys, cancellationToken)
                    .ConfigureAwait(false)
            );
        }
        else
        {
            // Resolved before the first delete, so a provider that cannot enlist leaves none ahead of it deleted.
            var enlistable = providers.OfType<IFeatureValueProvider>().Select(_Enlistable).ToList();

            if (enlistable.Count == 0)
            {
                UnitOfWorkEnlistment.RequireActive(unitOfWork, "enlisted feature delete");
            }

            foreach (var provider in enlistable)
            {
                removedGroups.AddRange(
                    await provider
                        .DeleteAllEnlistedAsync(unitOfWork, providerKeys, cancellationToken)
                        .ConfigureAwait(false)
                );
            }
        }

        _PublishChangedBatchAfterCommit(unitOfWork, removedGroups, providerName);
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
        FeatureValueScopeValidation.ValidatePrefixScope(providerName, providerKeyPrefix);
        FeatureValueScopeValidation.EnsurePrefixDeleteAllowed(providerName);

        var providers = _ProvidersNamed(providerName);
        var removedGroups = new CommittedFeatureDeleteGroups();

        if (providers.Count == 0)
        {
            removedGroups.AddRange(
                await valueStore
                    .DeleteByProviderKeyPrefixEnlistedAsync(
                        unitOfWork,
                        providerName,
                        providerKeyPrefix,
                        cancellationToken
                    )
                    .ConfigureAwait(false)
            );
        }
        else
        {
            // Resolved before the first delete, so a provider that cannot enlist leaves none ahead of it deleted.
            var enlistable = providers.OfType<IFeatureValueProvider>().Select(_Enlistable).ToList();

            if (enlistable.Count == 0)
            {
                UnitOfWorkEnlistment.RequireActive(unitOfWork, "enlisted feature delete");
            }

            foreach (var provider in enlistable)
            {
                removedGroups.AddRange(
                    await provider
                        .DeleteByProviderKeyPrefixEnlistedAsync(unitOfWork, providerKeyPrefix, cancellationToken)
                        .ConfigureAwait(false)
                );
            }
        }

        _PublishChangedBatchAfterCommit(unitOfWork, removedGroups, providerName);
    }

    private async Task _PublishChangedBatchAsync(CommittedFeatureDeleteGroups removedGroups, string providerName)
    {
        if (bus is null || removedGroups.IsEmpty)
        {
            return;
        }

        foreach (var (providerKey, removedNames) in removedGroups.Snapshot())
        {
            if (removedNames.Length > 0)
            {
                await _PublishChangedAsync(removedNames, providerName, providerKey).ConfigureAwait(false);
            }
        }
    }

    private void _PublishChangedBatchAfterCommit(
        IUnitOfWork unitOfWork,
        CommittedFeatureDeleteGroups removedGroups,
        string providerName
    )
    {
        if (bus is null || removedGroups.IsEmpty)
        {
            return;
        }

        var tenantId = currentTenant.Id;
        var tenantName = currentTenant.Name;

        unitOfWork.OnCompleted(async () =>
        {
            using (currentTenant.Change(tenantId, tenantName))
            {
                await _PublishChangedBatchAsync(removedGroups, providerName).ConfigureAwait(false);
            }
        });
    }

    private List<IFeatureValueReadProvider> _ProvidersNamed(string providerName)
    {
        return
        [
            .. valueProviderManager.ValueProviders.Where(p =>
                string.Equals(p.Name, providerName, StringComparison.Ordinal)
            ),
        ];
    }

    private static ValueTask<string?> _ResolveEffectiveKeyAsync(
        IFeatureValueProvider provider,
        string? rawKey,
        CapturedFeatureProviderKey captured,
        CancellationToken cancellationToken
    )
    {
        if (captured.HasValue)
        {
            return ValueTask.FromResult(captured.Value);
        }

        return provider is StoreFeatureValueProvider storeProvider
            ? storeProvider.ResolveProviderKeyAsync(rawKey, cancellationToken)
            : ValueTask.FromResult(rawKey);
    }

    private static void _AddDistinctKey(List<string?> keys, string? key)
    {
        foreach (var existing in keys)
        {
            if (string.Equals(existing, key, StringComparison.Ordinal))
            {
                return;
            }
        }

        keys.Add(key);
    }

    /// <summary>
    /// Announces an enlisted write once its unit commits, so a peer that re-reads on the announcement loads the
    /// committed value; a rolled-back unit announces nothing. The callback restores the write's tenant, which the
    /// announcement carries and the code completing the unit may no longer hold.
    /// </summary>
    private void _PublishChangedAfterCommit(
        IUnitOfWork unitOfWork,
        string[] featureNames,
        string providerName,
        List<string?> providerKeys
    )
    {
        if (bus is null || featureNames.Length == 0 || providerKeys.Count == 0)
        {
            return;
        }

        var tenantId = currentTenant.Id;
        var tenantName = currentTenant.Name;

        unitOfWork.OnCompleted(async () =>
        {
            using (currentTenant.Change(tenantId, tenantName))
            {
                foreach (var providerKey in providerKeys)
                {
                    await _PublishChangedAsync(featureNames, providerName, providerKey).ConfigureAwait(false);
                }
            }
        });
    }

    /// <summary>
    /// Announces a completed write so every instance holding a copy of the value, this one included, can re-read it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Published after the write, never before: a receiver that re-read on an announcement of a write that then
    /// failed would cache the old value and believe it fresh. An autonomous write has committed in the store's own
    /// context or connection when this runs; an enlisted write publishes from the unit's post-commit callback.
    /// </para>
    /// <para>
    /// Best-effort by design — messaging is optional, and a failed announcement must not fail the write that
    /// already succeeded, so publish failures are logged and swallowed. The cost of a lost message is that a
    /// peer keeps a stale copy until its own refresh, which is the behavior of a deployment with no bus at all.
    /// </para>
    /// </remarks>
    private async Task _PublishChangedAsync(string[] featureNames, string providerName, string? providerKey)
    {
        if (bus is null || featureNames.Length == 0)
        {
            return;
        }

        var message = new FeatureChangedMessage
        {
            FeatureNames = featureNames,
            ProviderName = providerName,
            ProviderKey = providerKey,
            OriginHostName = hostIdentity.HostName,
        };

        try
        {
            // The change is committed, so a caller that stops waiting must not keep peers serving the old value.
            await bus.PublishAsync(FeatureTopics.Changed, message, _ChangedPublishOptions, CancellationToken.None)
                .ConfigureAwait(false);
        }
#pragma warning disable CA1031 // The commit is durable; a lost announcement is logged, and peers refresh on expiry.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            _logger.LogFailedToPublishFeatureChanged(ex, providerName, providerKey, featureNames.Length);
        }
    }

    private async Task<FeatureValue> _CoreGetOrDefaultAsync(
        string name,
        string? providerName,
        string? providerKey,
        bool fallback = true,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(name);

        if (!fallback)
        {
            Argument.IsNotNull(providerName);
        }

        var definition = await definitionManager.FindAsync(name, cancellationToken).ConfigureAwait(false)
            ?? throw errorsDescriptor.FeatureIsNotDefined(name);

        return await _CoreGetOrDefaultAsync(definition, providerName, providerKey, fallback, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>Walks the provider chain for <paramref name="definition"/>.</summary>
    private async Task<FeatureValue> _CoreGetOrDefaultAsync(
        FeatureDefinition definition,
        string? providerName,
        string? providerKey,
        bool fallback,
        CancellationToken cancellationToken
    )
    {
        var name = definition.Name;
        var chain = _GetChain(definition, valueProviderManager.ValueProviders, providerName, fallback);
        var cached = await _ReadCachedChainAsync(chain, [definition], providerName, providerKey, cancellationToken)
            .ConfigureAwait(false);

        for (var i = 0; i < chain.Count; i++)
        {
            var provider = chain[i];
            var pk = string.Equals(provider.Name, providerName, StringComparison.Ordinal) ? providerKey : null;
            var value =
                cached?[i] is { } prefetched && prefetched.Entries.TryGetValue(name, out var hit) && hit.HasValue
                    ? hit.Value?.Value
                    : await provider
                        .GetOrDefaultAsync(definition, cached?[i]?.Key ?? pk, cancellationToken)
                        .ConfigureAwait(false);

            if (value is not null)
            {
                return new(name, value, new(provider.Name, pk));
            }
        }

        return new(name, Value: null, Provider: null);
    }

    /// <summary>
    /// The providers a read of <paramref name="definition"/> asks, in order: from the one the caller names, or from the
    /// first, leaving out those the definition does not accept.
    /// </summary>
    /// <remarks>
    /// Returns <paramref name="providers"/> itself when the read uses all of them, which is the usual read and so the one
    /// that must not copy. The result is not kept per definition, because a definition's rules can change in place.
    /// </remarks>
    private static IReadOnlyList<IFeatureValueReadProvider> _GetChain(
        FeatureDefinition definition,
        IReadOnlyList<IFeatureValueReadProvider> providers,
        string? providerName,
        bool fallback
    )
    {
        var start = 0;

        if (providerName is not null)
        {
            while (
                start < providers.Count && !string.Equals(providers[start].Name, providerName, StringComparison.Ordinal)
            )
            {
                start++;
            }
        }

        if (start == 0 && fallback && definition.Providers.Count == 0)
        {
            return providers;
        }

        var chain = new List<IFeatureValueReadProvider>(providers.Count - start);

        for (var i = start; i < providers.Count; i++)
        {
            var name = providers[i].Name;

            if (!fallback && !string.Equals(name, providerName, StringComparison.Ordinal))
            {
                break;
            }

            if (_AllowsProvider(definition, name))
            {
                chain.Add(providers[i]);
            }
        }

        return chain;
    }

    /// <summary>
    /// Reads the cached entries of every built-in store provider in <paramref name="chain"/> for
    /// <paramref name="features"/> in one cache call, indexed like the chain and keyed by feature name;
    /// <see langword="null"/> when fewer than two providers read the default store's cache, or that cache is known
    /// to have an in-process tier.
    /// </summary>
    /// <remarks>
    /// With a distributed cache each provider read is a network round trip, and the walk would otherwise make one per
    /// provider (tenant, then edition) for a feature set at neither. Only the sealed built-in providers qualify,
    /// because their reads are the store's reads unchanged; a hit is what that read returns, so the walk keeps its
    /// order and results and calls a provider only for a miss.
    /// </remarks>
    private static async Task<PrefetchedProvider?[]?> _ReadCachedChainAsync(
        IReadOnlyList<IFeatureValueReadProvider> chain,
        List<FeatureDefinition> features,
        string? providerName,
        string? providerKey,
        CancellationToken cancellationToken
    )
    {
        if (features.Count == 0)
        {
            return null;
        }

        FeatureValueStore? sharedStore = null;
        string?[]? providerKeys = null;
        bool[]? prefetched = null;
        var count = 0;

        for (var i = 0; i < chain.Count; i++)
        {
            if (
                chain[i] is not (TenantFeatureValueProvider or EditionFeatureValueProvider)
                || chain[i] is not StoreFeatureValueProvider { Store: FeatureValueStore store } storeProvider
            )
            {
                continue;
            }

            // An in-process tier answers a warm read for free, and the walk stops at the first provider with a value. The
            // batch would also ask for the providers after it, whose entries nobody loads, and so go to the remote tier on
            // every read.
            if (store.HasInProcessCache)
            {
                return null;
            }

            if (sharedStore is not null && !ReferenceEquals(sharedStore, store))
            {
                return null;
            }

            var pk = string.Equals(storeProvider.Name, providerName, StringComparison.Ordinal) ? providerKey : null;
            string? resolvedKey;

            if (storeProvider is EditionFeatureValueProvider edition)
            {
                // Resolving an unknown edition can fail or perform I/O even when the tenant value is cached,
                // and a null resolved key has no edition entry in storage or cache.
                if (!edition.TryResolveLocalKey(pk, out resolvedKey) || resolvedKey is null)
                {
                    continue;
                }
            }
            else
            {
                resolvedKey = await storeProvider.ResolveProviderKeyAsync(pk, cancellationToken).ConfigureAwait(false);

                if (resolvedKey is null && storeProvider.RequiresProviderKey)
                {
                    continue;
                }
            }

            sharedStore = store;
            providerKeys ??= new string?[chain.Count];
            prefetched ??= new bool[chain.Count];
            providerKeys[i] = resolvedKey;
            prefetched[i] = true;
            count++;
        }

        if (sharedStore is null || providerKeys is null || prefetched is null || count < 2)
        {
            return null;
        }

        // Flat, indexed (provider index * feature count + feature index).
        var cacheKeys = new string[chain.Count * features.Count];
        var allKeys = new List<string>(count * features.Count);

        for (var i = 0; i < chain.Count; i++)
        {
            if (!prefetched[i])
            {
                continue;
            }

            for (var f = 0; f < features.Count; f++)
            {
                var cacheKey = FeatureValueCacheItem.CalculateCacheKey(
                    features[f].Name,
                    chain[i].Name,
                    providerKeys[i]
                );
                cacheKeys[(i * features.Count) + f] = cacheKey;
                allKeys.Add(cacheKey);
            }
        }

        var entries = await sharedStore.GetCachedAsync(allKeys, cancellationToken).ConfigureAwait(false);
        var result = new PrefetchedProvider?[chain.Count];

        for (var i = 0; i < chain.Count; i++)
        {
            if (!prefetched[i])
            {
                continue;
            }

            var byName = new Dictionary<string, CacheValue<FeatureValueCacheItem>>(
                features.Count,
                StringComparer.Ordinal
            );

            for (var f = 0; f < features.Count; f++)
            {
                if (entries.TryGetValue(cacheKeys[(i * features.Count) + f], out var entry))
                {
                    byName[features[f].Name] = entry;
                }
            }

            result[i] = new(providerKeys[i], byName);
        }

        return result;
    }

    private sealed record PrefetchedProvider(
        string? Key,
        Dictionary<string, CacheValue<FeatureValueCacheItem>> Entries
    );

    /// <summary>
    /// Answers a provider's batch read from its prefetched entries when every name is a hit, else returns
    /// <see langword="null"/> so the provider reads (and loads its misses) itself.
    /// </summary>
    private static List<FeatureValue>? _TryAnswerFromCache(
        Dictionary<string, CacheValue<FeatureValueCacheItem>>? entries,
        FeatureDefinition[] features
    )
    {
        if (entries is null)
        {
            return null;
        }

        var values = new List<FeatureValue>(features.Length);

        foreach (var feature in features)
        {
            if (!entries.TryGetValue(feature.Name, out var entry) || !entry.HasValue)
            {
                return null;
            }

            values.Add(new FeatureValue(feature.Name, entry.Value?.Value));
        }

        return values;
    }
}

/// <summary>Structured log helpers for <see cref="FeatureManager"/>.</summary>
internal static partial class FeatureManagerLog
{
    [LoggerMessage(
        EventId = 1,
        EventName = "FailedToPublishFeatureChanged",
        Level = LogLevel.Warning,
        Message = "Failed to announce a feature change for provider {ProviderName} (key={ProviderKey}, names={NameCount}); the write succeeded and peers keep their copies until they re-read"
    )]
    internal static partial void LogFailedToPublishFeatureChanged(
        this ILogger logger,
        Exception exception,
        string providerName,
        string? providerKey,
        int nameCount
    );
}
