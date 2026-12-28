// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Hosting;
using Headless.Serializer;
using Microsoft.Extensions.DependencyInjection;

namespace Headless.Settings;

/// <summary>
/// Default implementation of <see cref="IStaticSettingDefinitionStore"/>. Builds the definition
/// dictionary once (thread-safe lazy) by invoking all registered <see cref="ISettingDefinitionProvider"/>
/// instances in a transient DI scope.
/// </summary>
/// <remarks>
/// Duplicate setting names registered by different providers are silently overwritten by the last
/// provider to define them; providers are invoked in the order they were registered.
/// </remarks>
internal sealed class StaticSettingDefinitionStore : IStaticSettingDefinitionStore
{
    private readonly IServiceProvider _serviceProvider;
    private readonly Lazy<Dictionary<string, SettingDefinition>> _settingDefinitions;

    // Materialized once alongside the dictionary: GetAllAsync used to copy the (immutable after lazy build)
    // dictionary into a fresh ImmutableList per call, and it runs on every settings batch read.
    private readonly Lazy<IReadOnlyList<SettingDefinition>> _orderedDefinitions;

    /// <summary>Initializes a new instance of <see cref="StaticSettingDefinitionStore"/>.</summary>
    /// <param name="serviceProvider">Used to resolve <see cref="ISettingDefinitionProvider"/> instances.</param>
    public StaticSettingDefinitionStore(IServiceProvider serviceProvider)
    {
        _serviceProvider = serviceProvider;
        _settingDefinitions = new(_CreateSettingDefinitions, isThreadSafe: true);
        _orderedDefinitions = new(() => _settingDefinitions.Value.Values.ToImmutableList(), isThreadSafe: true);
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<SettingDefinition>> GetAllAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        return Task.FromResult(_orderedDefinitions.Value);
    }

    /// <inheritdoc/>
    public Task<SettingDefinition?> GetOrDefaultAsync(string name, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var settingDefinition = _settingDefinitions.Value.GetOrDefault(name);

        return Task.FromResult(settingDefinition);
    }

    /// <summary>
    /// Builds the in-memory setting definitions dictionary by invoking all registered
    /// <see cref="ISettingDefinitionProvider"/> instances within a transient DI scope.
    /// </summary>
    private Dictionary<string, SettingDefinition> _CreateSettingDefinitions()
    {
        var settings = new Dictionary<string, SettingDefinition>(StringComparer.Ordinal);
        var context = new SettingDefinitionContext(settings, StorageJson.ForHost(_serviceProvider));

        using var scope = _serviceProvider.CreateScope();

        var providers = scope.ServiceProvider.GetServices<ISettingDefinitionProvider>().AsArray();

        for (var index = 0; index < providers.Length; index++)
        {
            if (!providers.IsRepeated(index, scope.ServiceProvider))
            {
                providers[index].Define(context);
            }
        }

        return settings;
    }
}

/// <summary>
/// Store for setting definitions that are defined statically in the current application memory
/// via <see cref="ISettingDefinitionProvider"/>.
/// </summary>
public interface IStaticSettingDefinitionStore
{
    /// <summary>Returns all statically registered setting definitions.</summary>
    /// <param name="cancellationToken">Token to cancel the operation.</param>
    /// <returns>A read-only list of all known <see cref="SettingDefinition"/> instances.</returns>
    Task<IReadOnlyList<SettingDefinition>> GetAllAsync(CancellationToken cancellationToken = default);

    /// <summary>Returns the setting definition with the given <paramref name="name"/>, or <see langword="null"/> if not found.</summary>
    /// <param name="name">The unique name of the setting definition to look up.</param>
    /// <param name="cancellationToken">Token to cancel the operation.</param>
    /// <returns>The matching <see cref="SettingDefinition"/>, or <see langword="null"/>.</returns>
    Task<SettingDefinition?> GetOrDefaultAsync(string name, CancellationToken cancellationToken = default);
}
