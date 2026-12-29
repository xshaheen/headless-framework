// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Headless.Settings;

/// <summary>Manages the ordered list of registered <see cref="ISettingValueReadProvider"/> instances.</summary>
public interface ISettingValueProviderManager
{
    /// <summary>
    /// Gets the registered setting value providers ordered by descending priority (user, tenant, global,
    /// configuration, default). Readers walk the list forward and take the first non-null value, so the
    /// entries after a requested provider are its fallback chain.
    /// </summary>
    IReadOnlyList<ISettingValueReadProvider> Providers { get; }
}

/// <summary>Default manager for resolving configured setting value providers.</summary>
internal sealed class SettingValueProviderManager : ISettingValueProviderManager
{
    private readonly IServiceProvider _serviceProvider;
    private readonly SettingManagementProvidersOptions _options;
    private readonly Lazy<List<ISettingValueReadProvider>> _lazyProviders;

    /// <summary>Initialises a new <see cref="SettingValueProviderManager"/>.</summary>
    /// <param name="serviceProvider">Used to resolve each registered provider type.</param>
    /// <param name="optionsAccessor">Options that list the provider types in registration order.</param>
    public SettingValueProviderManager(
        IServiceProvider serviceProvider,
        IOptions<SettingManagementProvidersOptions> optionsAccessor
    )
    {
        _serviceProvider = serviceProvider;
        _options = optionsAccessor.Value;
        _lazyProviders = new(_GetProviders, isThreadSafe: true);
    }

    /// <inheritdoc/>
    public IReadOnlyList<ISettingValueReadProvider> Providers => _lazyProviders.Value;

    /// <summary>Resolves and validates all configured provider instances.</summary>
    /// <exception cref="InvalidOperationException">Two or more registered providers share the same <see cref="ISettingValueReadProvider.Name"/>, or a provider declares no <see cref="ISettingValueReadProvider.Scope"/>.</exception>
    private List<ISettingValueReadProvider> _GetProviders()
    {
        // Registration lists providers lowest priority first (see SettingManagementProvidersOptions.ValueProviders); readers
        // expect the opposite, so the resolved list is reversed once here.
        var providers = _options
            .ValueProviders.Select(type => (ISettingValueReadProvider)_serviceProvider.GetRequiredService(type))
            .Reverse()
            .ToList();

        if (providers.Find(static provider => !Enum.IsDefined(provider.Scope)) is { } undeclared)
        {
            throw new InvalidOperationException(
                $"The setting value provider '{undeclared.Name}' ({undeclared.GetType().FullName}) declares no level. "
                    + $"Return a {nameof(SettingScope)} member from its {nameof(ISettingValueReadProvider.Scope)}."
            );
        }

        var multipleProviders = providers
            .GroupBy(p => p.Name, StringComparer.Ordinal)
            .FirstOrDefault(x => x.Skip(1).Any());

        if (multipleProviders is null)
        {
            return providers;
        }

        var providersText = multipleProviders.Select(p => p.GetType().FullName!).JoinAsString(Environment.NewLine);

        throw new InvalidOperationException(
            $"Duplicate setting value provider name detected: {multipleProviders.Key}. Providers:{Environment.NewLine}{providersText}"
        );
    }
}
