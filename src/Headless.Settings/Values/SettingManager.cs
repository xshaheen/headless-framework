// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using Headless.Caching;
using Headless.Checks;
using Headless.Context;
using Headless.Messaging;
using Headless.MultiTenancy;
using Headless.Primitives;
using Headless.Serializer;
using Headless.Settings.Resources;
using Headless.UnitOfWork;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Headless.Settings;

/// <summary>
/// Core implementation of <see cref="ISettingManager"/> that resolves, encrypts, and persists setting values across the
/// registered provider stack. Also backs <c>unit.Settings</c> (<see cref="IUnitOfWorkSettings"/>), whose writes run
/// inside the caller's unit of work.
/// </summary>
internal sealed class SettingManager(
    ISettingDefinitionManager definitionManager,
    ISettingValueStore valueStore,
    ISettingValueProviderManager valueProviderManager,
    ISettingEncryptionService encryptionService,
    ISettingErrorsDescriptor errorsDescriptor,
    IHostIdentityAccessor hostIdentity,
    ICurrentTenant currentTenant,
    IBus? bus = null,
    ILogger<SettingManager>? logger = null,
    IUserTenantResolver? userTenantResolver = null
) : ISettingManager, IUnitOfWorkSettings, IStorageJsonOptionsSource
{
    /// <inheritdoc/>
    public JsonSerializerOptions StorageJsonOptions { get; init; } = JsonConstants.DefaultStorageJsonOptions;

    // A system message: a change made from host scope carries no tenant, and its announcement must still reach peers
    // when the host requires a tenant on every publish.
    private static readonly PublishOptions _ChangedPublishOptions = new() { IsSystemMessage = true };

    private readonly ILogger _logger = logger ?? NullLogger<SettingManager>.Instance;

    private volatile ScopedProviders? _scopedProviders;

    /// <inheritdoc/>
    /// <exception cref="ArgumentNullException"><paramref name="setting"/> is <see langword="null"/>.</exception>
    /// <exception cref="Headless.Primitives.ConflictException">The setting is not defined.</exception>
    public Task<SettingValue> GetValueAsync(
        Setting setting,
        string? providerName = null,
        string? providerKey = null,
        bool fallback = true,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(setting);

        return _CoreGetOrDefaultAsync(setting.Name, providerName, providerKey, fallback, cancellationToken);
    }

    /// <inheritdoc/>
    /// <exception cref="ArgumentNullException"><paramref name="settings"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="settings"/> is empty.</exception>
    public async Task<Dictionary<string, SettingValue>> GetAllAsync(
        IReadOnlyCollection<Setting> settings,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNullOrEmpty(settings);

        // Matching against an ordinal set keeps the definition filter linear and folds duplicate names.
        var requestedNames = Argument.HasNoNulls(settings).Select(x => x.Name).ToHashSet(StringComparer.Ordinal);
        var allSettingDefinitions = await definitionManager.GetAllAsync(cancellationToken).ConfigureAwait(false);
        var settingDefinitions = allSettingDefinitions.Where(x => requestedNames.Contains(x.Name)).ToList();
        var definitionMap = settingDefinitions.ToDictionary(x => x.Name, StringComparer.Ordinal);

        // Accumulate the resolved value and its attributing provider per setting first, then build the
        // immutable SettingValue records at the end (Value is init-only on the record, so it cannot be
        // patched in place). The batch read carries no explicit provider key, so the attribution records
        // only the resolving provider name (Key stays null), matching GetAsync when called without a key.
        var resolvedValues = settingDefinitions.ToDictionary(x => x.Name, _ => (string?)null, StringComparer.Ordinal);
        var resolvedProviders = settingDefinitions.ToDictionary(
            x => x.Name,
            _ => (SettingValueProvider?)null,
            StringComparer.Ordinal
        );

        var processedNames = new HashSet<string>(StringComparer.Ordinal);
        var chain = valueProviderManager.Providers;
        var cached = await _ReadCachedChainAsync(
                chain,
                settingDefinitions,
                providerName: null,
                providerKey: null,
                tenantKey: null,
                cancellationToken
            )
            .ConfigureAwait(false);

        for (var i = 0; i < chain.Count; i++)
        {
            var provider = chain[i];
            var supportedDefinitions = settingDefinitions
                .Where(x => !processedNames.Contains(x.Name) && _AllowsProvider(x, provider))
                .ToArray();

            // A provider that supports none of the remaining definitions has nothing to read, and the store
            // refuses an empty name set, so asking it would fail the whole read.
            if (supportedDefinitions.Length == 0)
            {
                continue;
            }

            var settingValues = _TryAnswerFromCache(cached?[i]?.Entries, supportedDefinitions)
                ?? await provider
                    .GetAllAsync(supportedDefinitions, cancellationToken: cancellationToken)
                    .ConfigureAwait(false);
            var notNullValues = settingValues.Where(x => x.Value != null).ToList();

            foreach (var settingValue in notNullValues)
            {
                var settingDefinition = definitionMap[settingValue.Name];

                // Only providers that persist manager-encrypted writes hold ciphertext; plaintext sources
                // (defaults, configuration) would throw on decrypt — same rule as _CoreGetOrDefaultAsync.
                var value =
                    settingDefinition.IsEncrypted && provider.StoresEncryptedValues
                        ? await encryptionService
                            .DecryptAsync(
                                settingDefinition,
                                settingValue.Value,
                                provider.Name,
                                providerKey: null,
                                cancellationToken
                            )
                            .ConfigureAwait(false)
                        : settingValue.Value;

                // Providers are ordered highest priority first, so the first non-null value wins.
                if (resolvedValues.TryGetValue(settingValue.Name, out var existing) && existing is null)
                {
                    resolvedValues[settingValue.Name] = value;
                    resolvedProviders[settingValue.Name] = new SettingValueProvider(provider.Name, Key: null);
                }
            }

            foreach (var sv in notNullValues)
            {
                processedNames.Add(sv.Name);
            }

            if (processedNames.Count >= settingDefinitions.Count)
            {
                break;
            }
        }

        return settingDefinitions.ToDictionary(
            x => x.Name,
            x => new SettingValue(x.Name, resolvedValues[x.Name], resolvedProviders[x.Name]),
            StringComparer.Ordinal
        );
    }

    /// <inheritdoc/>
    /// <exception cref="ArgumentNullException"><paramref name="providerName"/> is <see langword="null"/>.</exception>
    public async Task<IReadOnlyList<SettingValue>> GetAllAsync(
        string providerName,
        string? providerKey = null,
        bool fallback = true,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(providerName);

        var settingDefinitions = await definitionManager.GetAllAsync(cancellationToken).ConfigureAwait(false);

        return await _GetAllFromProviderAsync(
                settingDefinitions,
                providerName,
                providerKey,
                fallback,
                tenantKey: null,
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <exception cref="ArgumentNullException"><paramref name="settings"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="providerName"/> is <see langword="null"/>.</exception>
    public async Task<IReadOnlyList<SettingValue>> GetAllAsync(
        IReadOnlyCollection<Setting> settings,
        string providerName,
        string? providerKey = null,
        bool fallback = true,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNullOrEmpty(settings);
        Argument.IsNotNull(providerName);

        var requestedNames = Argument.HasNoNulls(settings).Select(x => x.Name).ToHashSet(StringComparer.Ordinal);
        var allDefinitions = await definitionManager.GetAllAsync(cancellationToken).ConfigureAwait(false);

        // Narrowing to the requested names before the provider walk is the whole point: the caller pays
        // for the settings it asked for rather than for every setting the application happens to define.
        var settingDefinitions = allDefinitions.Where(x => requestedNames.Contains(x.Name)).ToList();

        return await _GetAllFromProviderAsync(
                settingDefinitions,
                providerName,
                providerKey,
                fallback,
                tenantKey: null,
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<SettingValue>> _GetAllFromProviderAsync(
        IReadOnlyList<SettingDefinition> settingDefinitions,
        string providerName,
        string? providerKey,
        bool fallback,
        string? tenantKey,
        CancellationToken cancellationToken
    )
    {
        var providers = valueProviderManager.Providers.SkipWhile(c =>
            !string.Equals(c.Name, providerName, StringComparison.Ordinal)
        );

        if (!fallback)
        {
            providers = providers.TakeWhile(c => string.Equals(c.Name, providerName, StringComparison.Ordinal));
        }

        var providerList = providers.ToList();

        if (providerList.Count == 0)
        {
            return [];
        }

        tenantKey ??= await _ResolveUserTenantAsync(providerName, providerKey, providerList, cancellationToken)
            .ConfigureAwait(false);

        var settingValues = new Dictionary<string, SettingValue>(StringComparer.Ordinal);

        // Non-inherited settings only ever consult the head of the chain while inherited ones walk it until
        // a value appears, so the two groups are resolved separately. Each provider is then asked once with
        // a batch instead of once per definition: every provider implements GetAllAsync as a single store
        // round-trip, so the previous nested loop cost one round-trip per definition per provider.
        var inherited = new List<SettingDefinition>();
        var notInherited = new List<SettingDefinition>();

        foreach (var setting in settingDefinitions)
        {
            (setting.IsInherited ? inherited : notInherited).Add(setting);
        }

        // SkipWhile guarantees the leading providers match providerName, so every one takes providerKey.
        var pendingNotInherited = notInherited.FindAll(setting => _AllowsProvider(setting, providerName));

        if (pendingNotInherited.Count != 0)
        {
            foreach (
                var provider in providerList.TakeWhile(c =>
                    string.Equals(c.Name, providerName, StringComparison.Ordinal)
                )
            )
            {
                if (pendingNotInherited.Count == 0)
                {
                    break;
                }

                var allowedNotInherited = pendingNotInherited.FindAll(setting => _AllowsProvider(setting, provider));

                if (allowedNotInherited.Count == 0)
                {
                    continue;
                }

                var notInheritedArray = allowedNotInherited.ToArray();
                var values = await provider
                    .GetAllAsync(notInheritedArray, providerKey, cancellationToken)
                    .ConfigureAwait(false);

                var resolved = _ToResolvedValues(values);

                if (resolved.Count == 0)
                {
                    continue;
                }

                var stillPending = new List<SettingDefinition>(pendingNotInherited.Count);

                foreach (var setting in pendingNotInherited)
                {
                    if (resolved.TryGetValue(setting.Name, out var value))
                    {
                        await _AddSettingValueAsync(
                                settingValues,
                                setting,
                                value,
                                provider,
                                providerKey,
                                cancellationToken
                            )
                            .ConfigureAwait(false);
                    }
                    else
                    {
                        stillPending.Add(setting);
                    }
                }

                pendingNotInherited = stillPending;
            }
        }

        var pending = inherited;
        var cachedInherited = await _ReadCachedChainAsync(
                providerList,
                pending,
                providerName,
                providerKey,
                tenantKey,
                cancellationToken
            )
            .ConfigureAwait(false);

        for (var i = 0; i < providerList.Count; i++)
        {
            var provider = providerList[i];

            if (pending.Count == 0)
            {
                break;
            }

            var pk = _KeyFor(provider.Name, providerName, providerKey, tenantKey);
            var allowed = pending.FindAll(setting => _AllowsProvider(setting, provider));

            // A setting restricted to other providers skips this one rather than reading a value it may not hold.
            if (allowed.Count == 0)
            {
                continue;
            }

            var allowedArray = allowed.ToArray();
            var values = _TryAnswerFromCache(cachedInherited?[i]?.Entries, allowedArray)
                ?? await provider.GetAllAsync(allowedArray, pk, cancellationToken).ConfigureAwait(false);
            var resolved = _ToResolvedValues(values);

            if (resolved.Count == 0)
            {
                continue;
            }

            var stillPending = new List<SettingDefinition>(pending.Count);

            foreach (var setting in pending)
            {
                if (_AllowsProvider(setting, provider) && resolved.TryGetValue(setting.Name, out var value))
                {
                    await _AddSettingValueAsync(settingValues, setting, value, provider, pk, cancellationToken)
                        .ConfigureAwait(false);
                }
                else
                {
                    stillPending.Add(setting);
                }
            }

            pending = stillPending;
        }

        // Emit in definition order: the previous per-definition loop populated the dictionary that way.
        var orderedValues = new List<SettingValue>(settingValues.Count);

        foreach (var setting in settingDefinitions)
        {
            if (settingValues.TryGetValue(setting.Name, out var settingValue))
            {
                orderedValues.Add(settingValue);
            }
        }

        // The spread wraps the list in the compiler's throw-on-mutate read-only view, matching the previous
        // implementation's return shape — callers must not be able to downcast and mutate manager state.
        return [.. orderedValues];
    }

    /// <summary>
    /// Whether <paramref name="setting"/> may be read through <paramref name="provider"/>: its provider list includes the
    /// provider, and its scope includes the provider's level.
    /// </summary>
    private static bool _AllowsProvider(SettingDefinition setting, ISettingValueReadProvider provider)
    {
        return provider.Scope <= setting.Scope && _AllowsProvider(setting, provider.Name);
    }

    /// <summary>Whether <paramref name="setting"/> lists the provider named <paramref name="providerName"/>; an empty list allows every provider.</summary>
    private static bool _AllowsProvider(SettingDefinition setting, string providerName)
    {
        return setting.Providers.Count == 0 || setting.Providers.Contains(providerName, StringComparer.Ordinal);
    }

    /// <summary>Indexes the values a provider actually stored; a <see langword="null"/> value means "not set here".</summary>
    private static Dictionary<string, string> _ToResolvedValues(List<SettingValue> providerValues)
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

    /// <summary>Decrypts when required and records the resolved value against the provider that supplied it.</summary>
    private async ValueTask _AddSettingValueAsync(
        Dictionary<string, SettingValue> settingValues,
        SettingDefinition setting,
        string? value,
        ISettingValueReadProvider resolvedProvider,
        string? resolvedProviderKey,
        CancellationToken cancellationToken
    )
    {
        if (setting.IsEncrypted && resolvedProvider.StoresEncryptedValues)
        {
            value = await encryptionService
                .DecryptAsync(setting, value, resolvedProvider.Name, resolvedProviderKey, cancellationToken)
                .ConfigureAwait(false);
        }

        if (value is not null)
        {
            settingValues[setting.Name] = new SettingValue(
                setting.Name,
                value,
                new SettingValueProvider(resolvedProvider.Name, resolvedProviderKey)
            );
        }
    }

    /// <inheritdoc/>
    /// <exception cref="ArgumentNullException"><paramref name="values"/> or <paramref name="providerName"/> is <see langword="null"/>.</exception>
    /// <exception cref="Headless.Primitives.ConflictException">A setting in <paramref name="values"/> is not defined, the provider named <paramref name="providerName"/> is not registered, or the resolved provider does not support write operations.</exception>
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
    public async Task<VersionedSettingValues> GetVersionedAsync(
        IReadOnlyCollection<Setting> settings,
        string providerName,
        string? providerKey = null,
        bool fallback = false,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNullOrEmpty(settings);
        Argument.IsNotNull(providerName);

        var definitions = new List<SettingDefinition>(settings.Count);

        // Ordinal, like the version: a duplicate in any other comparison is a different setting.
        foreach (var name in Argument.HasNoNulls(settings).Select(x => x.Name).Distinct(StringComparer.Ordinal))
        {
            definitions.Add(await _FindWritableAsync(name, providerName, cancellationToken).ConfigureAwait(false));
        }

        var providers = _ProvidersFrom(providerName);
        var provider = _VersionedProvider(providerName, _WriteProviders(providerName, providers));
        _EnsureScopesAllow(definitions, provider);
        var stored = await provider
            .GetAllVersionedAsync(definitions, providerKey, cancellationToken)
            .ConfigureAwait(false);
        var storedByName = new Dictionary<string, string?>(stored.Values.Count, StringComparer.Ordinal);

        foreach (var storedValue in stored.Values)
        {
            storedByName[storedValue.Name] = storedValue.Value;
        }

        var resolved = new Dictionary<string, SettingValue>(definitions.Count, StringComparer.Ordinal);
        var inheriting = new List<SettingDefinition>();

        foreach (var setting in definitions)
        {
            if (storedByName.GetValueOrDefault(setting.Name) is { } storedValue)
            {
                await _AddSettingValueAsync(resolved, setting, storedValue, provider, providerKey, cancellationToken)
                    .ConfigureAwait(false);
            }
            else if (fallback && setting.IsInherited)
            {
                inheriting.Add(setting);
            }
        }

        // An absent value shows what the scope inherits, the value it would get if it kept storing none. The version
        // covers only what this scope stores, the part a versioned write replaces.
        var nextProvider = providers.Find(p => !string.Equals(p.Name, providerName, StringComparison.Ordinal));

        if (inheriting.Count != 0 && nextProvider is not null)
        {
            var tenantKey = await _ResolveUserTenantAsync(providerName, providerKey, providers, cancellationToken)
                .ConfigureAwait(false);
            var inherited = await _GetAllFromProviderAsync(
                    inheriting,
                    nextProvider.Name,
                    providerKey: null,
                    fallback: true,
                    tenantKey,
                    cancellationToken
                )
                .ConfigureAwait(false);

            foreach (var value in inherited)
            {
                resolved[value.Name] = value;
            }
        }

        var values = definitions.ConvertAll(setting =>
            resolved.TryGetValue(setting.Name, out var value) ? value : new SettingValue(setting.Name, Value: null)
        );

        return new VersionedSettingValues(values, stored.Version);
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

    /// <summary>Returns the definition of <paramref name="settingName"/> when it may be written through the provider.</summary>
    private async Task<SettingDefinition> _FindWritableAsync(
        string settingName,
        string providerName,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(settingName);

        var setting = await definitionManager.FindAsync(settingName, cancellationToken).ConfigureAwait(false)
            ?? throw errorsDescriptor.NotDefined(settingName);

        if (!_AllowsProvider(setting, providerName))
        {
            throw errorsDescriptor.ProviderNotAllowed(settingName, providerName);
        }

        return setting;
    }

    /// <summary>Refuses a level narrower than the scope of any of <paramref name="settings"/>.</summary>
    private void _EnsureScopesAllow(List<SettingDefinition> settings, ISettingValueProvider provider)
    {
        if (settings.Find(setting => provider.Scope > setting.Scope) is { } refused)
        {
            throw errorsDescriptor.ScopeNotAllowed(refused.Name, refused.Scope, provider.Scope);
        }
    }

    /// <summary>Returns the provider chain from the first provider named <paramref name="providerName"/>.</summary>
    private List<ISettingValueReadProvider> _ProvidersFrom(string providerName)
    {
        var providers = valueProviderManager
            .Providers.SkipWhile(p => !string.Equals(p.Name, providerName, StringComparison.Ordinal))
            .ToList();

        return providers.Count == 0 ? throw errorsDescriptor.ProviderNotFound(providerName) : providers;
    }

    /// <summary>Returns every provider registered under <paramref name="providerName"/>, all of which must be writable.</summary>
    private List<ISettingValueProvider> _WriteProviders(string providerName, List<ISettingValueReadProvider> providers)
    {
        var writeProviders = new List<ISettingValueProvider>();

        foreach (
            var provider in providers.TakeWhile(p => string.Equals(p.Name, providerName, StringComparison.Ordinal))
        )
        {
            // Rejected before anything is written: a read-only provider found half-way through the write loop would
            // otherwise leave the providers ahead of it already written.
            writeProviders.Add(
                provider as ISettingValueProvider ?? throw errorsDescriptor.ProviderIsReadonly(providerName)
            );
        }

        return writeProviders;
    }

    /// <summary>Returns <paramref name="provider"/> when its writes can join a unit of work, and refuses it otherwise.</summary>
    private static IEnlistableSettingValueProvider _Enlistable(ISettingValueProvider provider)
    {
        return provider as IEnlistableSettingValueProvider
            ?? throw new NotSupportedException(
                $"The setting value provider '{provider.Name}' cannot write inside a unit of work. Write through the "
                    + $"injected ISettingManager, or implement {nameof(IEnlistableSettingValueProvider)}."
            );
    }

    /// <summary>The one provider a versioned group belongs to: a version covers one store, never several.</summary>
    private static ISettingValueProvider _VersionedProvider(
        string providerName,
        List<ISettingValueProvider> writeProviders
    )
    {
        return writeProviders is [var provider]
            ? provider
            : throw new NotSupportedException(
                $"{writeProviders.Count} setting value providers are registered under the name '{providerName}'. "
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
    /// Validates every setting and the provider, encrypts the values whose definition asks for it, and writes them
    /// through each provider registered under <paramref name="providerName"/>. With a unit, the writes run inside its
    /// transaction and the change is announced after it commits. With <paramref name="expectedVersion"/>, the one
    /// provider writes only while the group still has that version.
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
                UnitOfWorkEnlistment.RequireActive(unitOfWork, "enlisted setting write");
            }

            return string.Empty;
        }

        var requested = new List<KeyValuePair<SettingDefinition, string?>>(values.Count);

        foreach (var (settingName, value) in values)
        {
            var setting = await _FindWritableAsync(settingName, providerName, cancellationToken).ConfigureAwait(false);
            requested.Add(new(setting, value));
        }

        var providers = _ProvidersFrom(providerName);

        // A list for the case of more than one provider registered under the same name.
        var writeProviders = _WriteProviders(providerName, providers);

        // A null clears the value, which stays possible at a level the scope excludes: the value may be older than the
        // scope.
        var stored = requested.FindAll(static item => item.Value is not null).ConvertAll(static item => item.Key);
        writeProviders.ForEach(provider => _EnsureScopesAllow(stored, provider));

        if (expectedVersion is not null)
        {
            writeProviders = [_VersionedProvider(providerName, writeProviders)];
        }

        if (unitOfWork is not null)
        {
            // Refused before anything is written, so a provider that cannot enlist leaves none ahead of it written.
            writeProviders.ForEach(static provider => _Enlistable(provider));
        }

        var currentEncrypted = new Dictionary<string, string?>(StringComparer.Ordinal);
        if (
            expectedVersion is not null
            && writeProviders[0].StoresEncryptedValues
            && requested.Exists(static item => item.Key.IsEncrypted && item.Value is not null)
        )
        {
            IReadOnlyList<SettingValue> current;

            if (unitOfWork is null)
            {
                var group = await writeProviders[0]
                    .GetAllVersionedAsync(requested.ConvertAll(item => item.Key), providerKey, cancellationToken)
                    .ConfigureAwait(false);
                current = group.Values;
            }
            else
            {
                current = await writeProviders[0]
                    .GetAllEnlistedAsync(
                        unitOfWork,
                        [.. requested.Select(item => item.Key)],
                        providerKey,
                        cancellationToken
                    )
                    .ConfigureAwait(false);
            }

            foreach (var item in current)
            {
                currentEncrypted[item.Name] = item.Value;
            }
        }

        List<KeyValuePair<SettingDefinition, string?>>? encryptedWrites = null;
        if (writeProviders.Exists(static p => p.StoresEncryptedValues))
        {
            encryptedWrites = [];

            foreach (var (setting, value) in requested)
            {
                var storedValue = await _ResolveStoredValueAsync(
                        setting,
                        value,
                        providerName,
                        providerKey,
                        currentEncrypted.GetValueOrDefault(setting.Name),
                        cancellationToken
                    )
                    .ConfigureAwait(false);

                encryptedWrites.Add(new(setting, storedValue));
            }
        }

        var committedVersion = string.Empty;
        var publishedKeys = new List<string?>(writeProviders.Count);

        foreach (var provider in writeProviders)
        {
            var writes = provider.StoresEncryptedValues ? encryptedWrites! : requested;
            var capturedKey = new CapturedSettingProviderKey();

            using (CapturedSettingProviderKey.CaptureInto(capturedKey))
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

            var effectiveKey = _ResolveEffectiveKey(provider, providerKey, capturedKey);
            _AddDistinctKey(publishedKeys, effectiveKey);
        }

        var settingNames = values.Keys.ToArray();

        if (unitOfWork is null)
        {
            foreach (var publishedKey in publishedKeys)
            {
                await _PublishChangedAsync(settingNames, providerName, publishedKey).ConfigureAwait(false);
            }
        }
        else
        {
            _PublishChangedAfterCommit(unitOfWork, settingNames, providerName, publishedKeys);
        }

        return committedVersion;
    }

    /// <summary>
    /// Returns the value to store for <paramref name="setting"/>: encrypted when the definition asks for it, reusing
    /// <paramref name="existingCiphertext"/> when it already holds the same plaintext, and as given otherwise.
    /// </summary>
    private async Task<string?> _ResolveStoredValueAsync(
        SettingDefinition setting,
        string? value,
        string providerName,
        string? providerKey,
        string? existingCiphertext,
        CancellationToken cancellationToken
    )
    {
        if (setting.IsEncrypted)
        {
            if (value is null)
            {
                return null;
            }

            if (existingCiphertext is not null)
            {
                var plaintext = await encryptionService
                    .DecryptAsync(setting, existingCiphertext, providerName, providerKey, cancellationToken)
                    .ConfigureAwait(false);
                if (string.Equals(plaintext, value, StringComparison.Ordinal))
                {
                    return existingCiphertext;
                }
            }

            value = await encryptionService
                .EncryptAsync(setting, value, providerName, providerKey, cancellationToken)
                .ConfigureAwait(false);
        }

        return value;
    }

    /// <summary>
    /// Whether the call names a user from host scope with a Tenant provider below it. The Tenant provider reads the
    /// ambient tenant, which here is the host, not the tenant the user belongs to. A call for the current user (no key),
    /// or from inside a tenant, already falls back through the right chain.
    /// </summary>
    private bool _NamesUserOutsideTenant(
        string? providerName,
        string? providerKey,
        IEnumerable<ISettingValueReadProvider> chain
    )
    {
        return providerKey is not null
            && currentTenant.Id is null
            && string.Equals(providerName, SettingValueProviderNames.User, StringComparison.Ordinal)
            && chain.Any(p => string.Equals(p.Name, SettingValueProviderNames.Tenant, StringComparison.Ordinal));
    }

    /// <summary>
    /// The tenant key the Tenant provider reads with when the call names a user from host scope: the user's tenant from
    /// <see cref="IUserTenantResolver"/>. <see langword="null"/> keeps the ambient tenant, which is the case without a
    /// resolver, for any other call, and for a user the resolver places in no tenant.
    /// </summary>
    private async ValueTask<string?> _ResolveUserTenantAsync(
        string? providerName,
        string? providerKey,
        IEnumerable<ISettingValueReadProvider> chain,
        CancellationToken cancellationToken
    )
    {
        if (
            userTenantResolver is null
            || providerKey is null
            || !_NamesUserOutsideTenant(providerName, providerKey, chain)
        )
        {
            return null;
        }

        return await userTenantResolver.GetTenantIdAsync(providerKey, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The key <paramref name="name"/> reads with: the caller's key for the provider the call names, otherwise the
    /// resolved user tenant for the Tenant provider, and <see langword="null"/> (the provider's ambient key) otherwise.
    /// A fallback read that starts at the Tenant provider names it without a key, so it takes the resolved tenant too.
    /// </summary>
    private static string? _KeyFor(string name, string? providerName, string? providerKey, string? tenantKey)
    {
        var key = string.Equals(name, providerName, StringComparison.Ordinal) ? providerKey : null;

        return key
            ?? (string.Equals(name, SettingValueProviderNames.Tenant, StringComparison.Ordinal) ? tenantKey : null);
    }

    /// <inheritdoc/>
    public async Task DeleteAndCommitAsync(
        string providerName,
        string providerKey,
        CancellationToken cancellationToken = default
    )
    {
        // The Tenant and User providers read a null key as the ambient tenant or user, which the caller never named.
        Argument.IsNotNull(providerName);
        Argument.IsPortableKey(providerName);
        Argument.IsNotNull(providerKey);
        Argument.IsPortableKey(providerKey);

        var providers = _ProvidersNamed(providerName);
        var removedGroups = new CommittedSettingDeleteGroups();

        try
        {
            if (providers.Count == 0)
            {
                var removedNames = new HashSet<string>(StringComparer.Ordinal);

                try
                {
                    using var committedDeletes = CommittedSettingDeletes.CollectInto(removedNames);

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

            foreach (var provider in providers.OfType<ISettingValueProvider>())
            {
                var removedNames = new HashSet<string>(StringComparer.Ordinal);
                var capturedKey = new CapturedSettingProviderKey();
                var recorded = false;

                try
                {
                    using (CommittedSettingDeletes.CollectInto(removedNames))
                    using (CapturedSettingProviderKey.CaptureInto(capturedKey))
                    {
                        removedNames.UnionWith(
                            await provider.DeleteAllAsync(providerKey, cancellationToken).ConfigureAwait(false)
                        );
                    }

                    if (removedNames.Count > 0)
                    {
                        var effectiveKey = _ResolveEffectiveKey(provider, providerKey, capturedKey);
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
        SettingValueScopeValidation.ValidateProviderKeysScope(providerName, providerKeys);

        if (providerKeys.Count == 0)
        {
            return;
        }

        var providers = _ProvidersNamed(providerName);
        var removedGroups = new CommittedSettingDeleteGroups();

        try
        {
            using var committedDeletes = CommittedSettingDeletes.CollectGroupedInto(removedGroups);

            if (providers.Count == 0)
            {
                removedGroups.AddRange(
                    await valueStore.DeleteAsync(providerName, providerKeys, cancellationToken).ConfigureAwait(false)
                );
            }

            foreach (var provider in providers.OfType<ISettingValueProvider>())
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
        SettingValueScopeValidation.ValidatePrefixScope(providerName, providerKeyPrefix);
        SettingValueScopeValidation.EnsurePrefixDeleteAllowed(providerName);

        var providers = _ProvidersNamed(providerName);
        var removedGroups = new CommittedSettingDeleteGroups();

        try
        {
            using var committedDeletes = CommittedSettingDeletes.CollectGroupedInto(removedGroups);

            if (providers.Count == 0)
            {
                removedGroups.AddRange(
                    await valueStore
                        .DeleteByProviderKeyPrefixAsync(providerName, providerKeyPrefix, cancellationToken)
                        .ConfigureAwait(false)
                );
            }

            foreach (var provider in providers.OfType<ISettingValueProvider>())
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

        // The Tenant and User providers read a null key as the ambient tenant or user, which the caller never named.
        Argument.IsNotNull(providerName);
        Argument.IsPortableKey(providerName);
        Argument.IsNotNull(providerKey);
        Argument.IsPortableKey(providerKey);

        var providers = _ProvidersNamed(providerName);
        var removedGroups = new CommittedSettingDeleteGroups();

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
            var enlistable = providers.OfType<ISettingValueProvider>().Select(_Enlistable).ToList();

            if (enlistable.Count == 0)
            {
                UnitOfWorkEnlistment.RequireActive(unitOfWork, "enlisted setting delete");
            }

            foreach (var provider in enlistable)
            {
                var capturedKey = new CapturedSettingProviderKey();
                IReadOnlyList<string> removedNames;

                using (CapturedSettingProviderKey.CaptureInto(capturedKey))
                {
                    removedNames = await provider
                        .DeleteAllEnlistedAsync(unitOfWork, providerKey, cancellationToken)
                        .ConfigureAwait(false);
                }

                if (removedNames.Count > 0)
                {
                    var effectiveKey = _ResolveEffectiveKey(provider, providerKey, capturedKey);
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
        SettingValueScopeValidation.ValidateProviderKeysScope(providerName, providerKeys);

        if (providerKeys.Count == 0)
        {
            UnitOfWorkEnlistment.RequireActive(unitOfWork, "enlisted setting delete");

            return;
        }

        var providers = _ProvidersNamed(providerName);
        var removedGroups = new CommittedSettingDeleteGroups();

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
            var enlistable = providers.OfType<ISettingValueProvider>().Select(_Enlistable).ToList();

            if (enlistable.Count == 0)
            {
                UnitOfWorkEnlistment.RequireActive(unitOfWork, "enlisted setting delete");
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
        SettingValueScopeValidation.ValidatePrefixScope(providerName, providerKeyPrefix);
        SettingValueScopeValidation.EnsurePrefixDeleteAllowed(providerName);

        var providers = _ProvidersNamed(providerName);
        var removedGroups = new CommittedSettingDeleteGroups();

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
            var enlistable = providers.OfType<ISettingValueProvider>().Select(_Enlistable).ToList();

            if (enlistable.Count == 0)
            {
                UnitOfWorkEnlistment.RequireActive(unitOfWork, "enlisted setting delete");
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

    private async Task _PublishChangedBatchAsync(CommittedSettingDeleteGroups removedGroups, string providerName)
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
        CommittedSettingDeleteGroups removedGroups,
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

    private List<ISettingValueReadProvider> _ProvidersNamed(string providerName)
    {
        return
        [
            .. valueProviderManager.Providers.Where(p => string.Equals(p.Name, providerName, StringComparison.Ordinal)),
        ];
    }

    private static string? _ResolveEffectiveKey(
        ISettingValueProvider provider,
        string? rawKey,
        CapturedSettingProviderKey captured
    )
    {
        if (captured.HasValue)
        {
            return captured.Value;
        }

        return provider is StoreSettingValueProvider storeProvider ? storeProvider.ResolveProviderKey(rawKey) : rawKey;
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
        string[] settingNames,
        string providerName,
        List<string?> providerKeys
    )
    {
        if (bus is null || settingNames.Length == 0 || providerKeys.Count == 0)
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
                    await _PublishChangedAsync(settingNames, providerName, providerKey).ConfigureAwait(false);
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
    private async Task _PublishChangedAsync(string[] settingNames, string providerName, string? providerKey)
    {
        if (bus is null || settingNames.Length == 0)
        {
            return;
        }

        var message = new SettingChangedMessage
        {
            SettingNames = settingNames,
            ProviderName = providerName,
            ProviderKey = providerKey,
            OriginHostName = hostIdentity.HostName,
        };

        try
        {
            // The change is committed, so a caller that stops waiting must not keep peers serving the old value.
            await bus.PublishAsync(SettingTopics.Changed, message, _ChangedPublishOptions, CancellationToken.None)
                .ConfigureAwait(false);
        }
#pragma warning disable CA1031 // The commit is durable; a lost announcement is logged, and peers refresh on expiry.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            _logger.LogFailedToPublishSettingChanged(ex, providerName, providerKey, settingNames.Length);
        }
    }

    /// <summary>Resolves a setting value by walking the provider chain, applying decryption when required, and attributing the resolving provider.</summary>
    private async Task<SettingValue> _CoreGetOrDefaultAsync(
        string settingName,
        string? providerName,
        string? providerKey,
        bool fallback = true,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(settingName);

        if (!fallback)
        {
            Argument.IsNotNull(providerName);
        }

        var definition = await definitionManager.FindAsync(settingName, cancellationToken).ConfigureAwait(false)
            ?? throw errorsDescriptor.NotDefined(settingName);

        return await _CoreGetOrDefaultAsync(
                definition,
                providerName,
                providerKey,
                fallback,
                tenantKey: null,
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Walks the provider chain for <paramref name="definition"/>. A non-null <paramref name="tenantKey"/> is the key
    /// the Tenant provider reads with; otherwise it is resolved from the call.
    /// </summary>
    private async Task<SettingValue> _CoreGetOrDefaultAsync(
        SettingDefinition definition,
        string? providerName,
        string? providerKey,
        bool fallback,
        string? tenantKey,
        CancellationToken cancellationToken
    )
    {
        var settingName = definition.Name;
        var chain = _GetChain(definition, valueProviderManager.Providers, providerName, fallback);
        tenantKey ??= await _ResolveUserTenantAsync(providerName, providerKey, chain, cancellationToken)
            .ConfigureAwait(false);
        var cached = await _ReadCachedChainAsync(
                chain,
                settingName,
                providerName,
                providerKey,
                tenantKey,
                cancellationToken
            )
            .ConfigureAwait(false);

        for (var i = 0; i < chain.Count; i++)
        {
            var provider = chain[i];
            var pk = _KeyFor(provider.Name, providerName, providerKey, tenantKey);
            var value =
                cached?[i].HasValue == true
                    ? cached[i].Value?.Value
                    : await provider.GetOrDefaultAsync(definition, pk, cancellationToken).ConfigureAwait(false);

            if (value is null)
            {
                continue;
            }

            if (definition.IsEncrypted && provider.StoresEncryptedValues)
            {
                value = await encryptionService
                    .DecryptAsync(definition, value, provider.Name, pk, cancellationToken)
                    .ConfigureAwait(false);
            }

            return new SettingValue(settingName, value, new SettingValueProvider(provider.Name, pk));
        }

        return new SettingValue(settingName, Value: null, Provider: null);
    }

    /// <summary>
    /// The providers a read of <paramref name="definition"/> asks, in order: from the one the caller names, or from the
    /// first, leaving out those the definition does not accept.
    /// </summary>
    /// <remarks>
    /// The usual read starts at the first provider and restricts none by name, so it must not copy: it gets a list kept per
    /// scope. The result is not kept per definition, because a definition's provider list can change in place.
    /// </remarks>
    private IReadOnlyList<ISettingValueReadProvider> _GetChain(
        SettingDefinition definition,
        IReadOnlyList<ISettingValueReadProvider> providers,
        string? providerName,
        bool fallback
    )
    {
        // A non-inherited setting does not fall back below a provider the caller names. With no provider named the
        // read resolves the whole chain, as the batch read does; narrowing to "providers named null" would always
        // read nothing.
        var namedOnly = !fallback || (!definition.IsInherited && providerName is not null);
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

        if (start == 0 && !namedOnly && definition.Providers.Count == 0)
        {
            return _ProvidersWithin(providers, definition.Scope);
        }

        var chain = new List<ISettingValueReadProvider>(providers.Count - start);

        for (var i = start; i < providers.Count; i++)
        {
            var name = providers[i].Name;

            if (namedOnly && !string.Equals(name, providerName, StringComparison.Ordinal))
            {
                break;
            }

            if (_AllowsProvider(definition, providers[i]))
            {
                chain.Add(providers[i]);
            }
        }

        return chain;
    }

    /// <summary>The providers whose level <paramref name="scope"/> includes, in the order of <paramref name="providers"/>.</summary>
    private IReadOnlyList<ISettingValueReadProvider> _ProvidersWithin(
        IReadOnlyList<ISettingValueReadProvider> providers,
        SettingScope scope
    )
    {
        // The narrowest scope includes every level.
        if (scope is SettingScope.User)
        {
            return providers;
        }

        // Two reads that race build equal lists, and either may win.
        var kept = _scopedProviders;

        if (kept is null || !ReferenceEquals(kept.Source, providers))
        {
            _scopedProviders = kept = new ScopedProviders(
                providers,
                Global: [.. providers.Where(static provider => provider.Scope <= SettingScope.Global)],
                Tenant: [.. providers.Where(static provider => provider.Scope <= SettingScope.Tenant)]
            );
        }

        return scope is SettingScope.Tenant ? kept.Tenant : kept.Global;
    }

    /// <summary>The providers of <paramref name="Source"/> that a setting of each scope may read.</summary>
    private sealed record ScopedProviders(
        IReadOnlyList<ISettingValueReadProvider> Source,
        ISettingValueReadProvider[] Global,
        ISettingValueReadProvider[] Tenant
    );

    /// <summary>
    /// Reads the cached entry of every store-backed provider in <paramref name="chain"/> in one cache call, indexed
    /// like the chain; <see langword="null"/> when fewer than two providers read the default store's cache, or that
    /// cache is known to have an in-process tier.
    /// </summary>
    /// <remarks>
    /// With a distributed cache each provider read is a network round trip, and the walk would otherwise make one per
    /// provider (user, then tenant, then global) for a setting set at none of them. A hit is what the provider's own
    /// read returns, so the walk keeps its order and results and calls a provider only for a miss.
    /// </remarks>
    private static async Task<CacheValue<SettingValueCacheItem>[]?> _ReadCachedChainAsync(
        IReadOnlyList<ISettingValueReadProvider> chain,
        string settingName,
        string? providerName,
        string? providerKey,
        string? tenantKey,
        CancellationToken cancellationToken
    )
    {
        SettingValueStore? sharedStore = null;
        string?[]? cacheKeys = null;
        var count = 0;

        for (var i = 0; i < chain.Count; i++)
        {
            if (chain[i] is not StoreSettingValueProvider { Store: SettingValueStore store } storeProvider)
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

            var pk = _KeyFor(storeProvider.Name, providerName, providerKey, tenantKey);
            var resolvedKey = storeProvider.ResolveProviderKey(pk);

            if (resolvedKey is null && storeProvider.RequiresProviderKey)
            {
                continue;
            }

            sharedStore = store;
            cacheKeys ??= new string?[chain.Count];
            cacheKeys[i] = SettingValueCacheItem.CalculateCacheKey(settingName, storeProvider.Name, resolvedKey);
            count++;
        }

        if (sharedStore is null || cacheKeys is null || count < 2)
        {
            return null;
        }

        var entries = await sharedStore
            .GetCachedAsync(cacheKeys.OfType<string>(), cancellationToken)
            .ConfigureAwait(false);

        var result = new CacheValue<SettingValueCacheItem>[chain.Count];

        for (var i = 0; i < cacheKeys.Length; i++)
        {
            if (cacheKeys[i] is { } cacheKey && entries.TryGetValue(cacheKey, out var entry))
            {
                result[i] = entry;
            }
        }

        return result;
    }

    /// <summary>
    /// Reads the cached entries of every store-backed provider in <paramref name="chain"/> for
    /// <paramref name="settings"/> in one cache call, indexed like the chain and keyed by setting name;
    /// <see langword="null"/> when fewer than two providers read the default store's cache, or that cache is known
    /// to have an in-process tier.
    /// </summary>
    private static async Task<PrefetchedProvider?[]?> _ReadCachedChainAsync(
        IReadOnlyList<ISettingValueReadProvider> chain,
        List<SettingDefinition> settings,
        string? providerName,
        string? providerKey,
        string? tenantKey,
        CancellationToken cancellationToken
    )
    {
        if (settings.Count == 0)
        {
            return null;
        }

        SettingValueStore? sharedStore = null;
        string?[]? resolvedKeys = null;
        bool[]? prefetched = null;
        var count = 0;

        for (var i = 0; i < chain.Count; i++)
        {
            if (chain[i] is not StoreSettingValueProvider { Store: SettingValueStore store } storeProvider)
            {
                continue;
            }

            // An in-process tier makes the batch the dearer read, as in the single-setting overload.
            if (store.HasInProcessCache)
            {
                return null;
            }

            if (sharedStore is not null && !ReferenceEquals(sharedStore, store))
            {
                return null;
            }

            var pk = _KeyFor(storeProvider.Name, providerName, providerKey, tenantKey);
            var resolvedKey = storeProvider.ResolveProviderKey(pk);

            if (resolvedKey is null && storeProvider.RequiresProviderKey)
            {
                continue;
            }

            sharedStore = store;
            resolvedKeys ??= new string?[chain.Count];
            prefetched ??= new bool[chain.Count];
            resolvedKeys[i] = resolvedKey;
            prefetched[i] = true;
            count++;
        }

        if (sharedStore is null || resolvedKeys is null || prefetched is null || count < 2)
        {
            return null;
        }

        // Flat, indexed (provider index * setting count + setting index).
        var cacheKeys = new string?[chain.Count * settings.Count];
        var allKeys = new List<string>(count * settings.Count);

        for (var i = 0; i < chain.Count; i++)
        {
            if (!prefetched[i])
            {
                continue;
            }

            for (var s = 0; s < settings.Count; s++)
            {
                if (!_AllowsProvider(settings[s], chain[i]))
                {
                    continue;
                }

                var cacheKey = SettingValueCacheItem.CalculateCacheKey(
                    settings[s].Name,
                    chain[i].Name,
                    resolvedKeys[i]
                );
                cacheKeys[(i * settings.Count) + s] = cacheKey;
                allKeys.Add(cacheKey);
            }
        }

        if (allKeys.Count == 0)
        {
            return null;
        }

        var entries = await sharedStore.GetCachedAsync(allKeys, cancellationToken).ConfigureAwait(false);
        var result = new PrefetchedProvider?[chain.Count];

        for (var i = 0; i < chain.Count; i++)
        {
            if (!prefetched[i])
            {
                continue;
            }

            var byName = new Dictionary<string, CacheValue<SettingValueCacheItem>>(
                settings.Count,
                StringComparer.Ordinal
            );

            for (var s = 0; s < settings.Count; s++)
            {
                if (cacheKeys[(i * settings.Count) + s] is { } cacheKey && entries.TryGetValue(cacheKey, out var entry))
                {
                    byName[settings[s].Name] = entry;
                }
            }

            result[i] = new(byName);
        }

        return result;
    }

    private sealed record PrefetchedProvider(Dictionary<string, CacheValue<SettingValueCacheItem>> Entries);

    /// <summary>
    /// Answers a provider's batch read from its prefetched entries when every name is a hit, else returns
    /// <see langword="null"/> so the provider reads (and loads its misses) itself.
    /// </summary>
    private static List<SettingValue>? _TryAnswerFromCache(
        Dictionary<string, CacheValue<SettingValueCacheItem>>? entries,
        SettingDefinition[] settings
    )
    {
        if (entries is null)
        {
            return null;
        }

        var values = new List<SettingValue>(settings.Length);

        foreach (var setting in settings)
        {
            if (!entries.TryGetValue(setting.Name, out var entry) || !entry.HasValue)
            {
                return null;
            }

            values.Add(new SettingValue(setting.Name, entry.Value?.Value));
        }

        return values;
    }
}

/// <summary>Structured log helpers for <see cref="SettingManager"/>.</summary>
internal static partial class SettingManagerLog
{
    [LoggerMessage(
        EventId = 1,
        EventName = "FailedToPublishSettingChanged",
        Level = LogLevel.Warning,
        Message = "Failed to announce a setting change for provider {ProviderName} (key={ProviderKey}, names={NameCount}); the write succeeded and peers keep their copies until they re-read"
    )]
    internal static partial void LogFailedToPublishSettingChanged(
        this ILogger logger,
        Exception exception,
        string providerName,
        string? providerKey,
        int nameCount
    );
}
