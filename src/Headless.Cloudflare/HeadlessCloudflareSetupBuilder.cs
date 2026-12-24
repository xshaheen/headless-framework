// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Http.Resilience;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Headless.Cloudflare;

/// <summary>Selects the Cloudflare features <c>AddHeadlessCloudflare</c> registers.</summary>
[PublicAPI]
public sealed class HeadlessCloudflareSetupBuilder
{
    private readonly HashSet<string> _zoneNames = [with(StringComparer.Ordinal)];
    private readonly HashSet<string> _features = [with(StringComparer.Ordinal)];
    private bool _hasDefaultZone;

    internal HeadlessCloudflareSetupBuilder() { }

    internal List<Action<IServiceCollection>> Registrations { get; } = [];

    internal IReadOnlySet<string> ZoneNames => _zoneNames;

    internal bool HasCachePurge => _hasDefaultZone || _zoneNames.Count > 0;

    internal bool HasIpRanges { get; private set; }

    /// <summary>
    /// Set by a feature that reads <see cref="ICloudflareIpRangeProvider"/>, so <c>AddHeadlessCloudflare</c> registers
    /// the default ranges when the application did not call <c>UseIpRanges</c>, before or after the feature.
    /// </summary>
    internal bool RequiresIpRanges { get; set; }

    /// <summary>Records a feature another package adds to the builder; <see langword="false"/> when it is already added.</summary>
    internal bool TryAddFeature(string feature) => _features.Add(feature);

    /// <summary>Returns <see langword="true"/> when another package added <paramref name="feature"/> to the builder.</summary>
    internal bool HasFeature(string feature) => _features.Contains(feature);

    #region IP ranges

    /// <summary>
    /// Registers <see cref="ICloudflareIpRangeProvider"/> with the compiled-in Cloudflare ranges, binding
    /// <see cref="CloudflareIpRangeOptions"/> from the <see cref="CloudflareIpRangeOptions.SectionPath"/>
    /// (<c>Headless:Cloudflare:IpRanges</c>) configuration section when <see cref="IConfiguration"/> is registered, or
    /// using defaults.
    /// </summary>
    /// <returns>The builder for chaining.</returns>
    /// <exception cref="InvalidOperationException">The IP ranges are already configured.</exception>
    public HeadlessCloudflareSetupBuilder UseIpRanges() =>
        _UseIpRanges(static services =>
            services.ConfigureOptionalSection<CloudflareIpRangeOptions, CloudflareIpRangeOptionsValidator>(
                CloudflareIpRangeOptions.SectionPath
            )
        );

    /// <summary>Registers <see cref="ICloudflareIpRangeProvider"/>, binding <see cref="CloudflareIpRangeOptions"/> from configuration.</summary>
    /// <param name="configuration">The configuration section to bind, such as <c>Headless:Cloudflare:IpRanges</c>.</param>
    /// <returns>The builder for chaining.</returns>
    /// <exception cref="InvalidOperationException">The IP ranges are already configured.</exception>
    public HeadlessCloudflareSetupBuilder UseIpRanges(IConfiguration configuration)
    {
        Argument.IsNotNull(configuration);

        return _UseIpRanges(services =>
            services.Configure<CloudflareIpRangeOptions, CloudflareIpRangeOptionsValidator>(configuration)
        );
    }

    /// <summary>Registers <see cref="ICloudflareIpRangeProvider"/>, configuring <see cref="CloudflareIpRangeOptions"/> through a delegate.</summary>
    /// <param name="setupAction">The delegate that configures the options.</param>
    /// <returns>The builder for chaining.</returns>
    /// <exception cref="InvalidOperationException">The IP ranges are already configured.</exception>
    public HeadlessCloudflareSetupBuilder UseIpRanges(Action<CloudflareIpRangeOptions> setupAction)
    {
        Argument.IsNotNull(setupAction);

        return _UseIpRanges(services =>
            services.Configure<CloudflareIpRangeOptions, CloudflareIpRangeOptionsValidator>(setupAction)
        );
    }

    /// <summary>
    /// Registers <see cref="ICloudflareIpRangeProvider"/>, configuring <see cref="CloudflareIpRangeOptions"/> through a
    /// delegate that can read services.
    /// </summary>
    /// <param name="setupAction">The delegate that configures the options.</param>
    /// <returns>The builder for chaining.</returns>
    /// <exception cref="InvalidOperationException">The IP ranges are already configured.</exception>
    public HeadlessCloudflareSetupBuilder UseIpRanges(Action<CloudflareIpRangeOptions, IServiceProvider> setupAction)
    {
        Argument.IsNotNull(setupAction);

        return _UseIpRanges(services =>
            services.Configure<CloudflareIpRangeOptions, CloudflareIpRangeOptionsValidator>(setupAction)
        );
    }

    #endregion

    #region Default zone

    /// <summary>
    /// Registers an unkeyed <see cref="ICloudflareCachePurger"/> for one zone, binding
    /// <see cref="CloudflareCachePurgerOptions"/> from the <see cref="CloudflareCachePurgerOptions.SectionPath"/>
    /// (<c>Headless:Cloudflare:CachePurge</c>) configuration section.
    /// </summary>
    /// <returns>The builder for chaining.</returns>
    /// <exception cref="InvalidOperationException">The default zone is already configured.</exception>
    public HeadlessCloudflareSetupBuilder UseCachePurge() =>
        _UseCachePurge(static services =>
            services.Configure<CloudflareCachePurgerOptions, CloudflareCachePurgerOptionsValidator>(
                CloudflareCachePurgerOptions.SectionPath,
                CloudflareDefaults.DefaultCachePurgeSlot
            )
        );

    /// <summary>
    /// Registers an unkeyed <see cref="ICloudflareCachePurger"/> for one zone, binding
    /// <see cref="CloudflareCachePurgerOptions"/> from configuration.
    /// </summary>
    /// <param name="configuration">The configuration section to bind, such as <c>Headless:Cloudflare:CachePurge</c>.</param>
    /// <returns>The builder for chaining.</returns>
    /// <exception cref="InvalidOperationException">The default zone is already configured.</exception>
    public HeadlessCloudflareSetupBuilder UseCachePurge(IConfiguration configuration)
    {
        Argument.IsNotNull(configuration);

        return _UseCachePurge(services =>
            services.Configure<CloudflareCachePurgerOptions, CloudflareCachePurgerOptionsValidator>(
                configuration,
                CloudflareDefaults.DefaultCachePurgeSlot
            )
        );
    }

    /// <summary>
    /// Registers an unkeyed <see cref="ICloudflareCachePurger"/> for one zone, configuring
    /// <see cref="CloudflareCachePurgerOptions"/> through a delegate.
    /// </summary>
    /// <param name="setupAction">The delegate that configures the options.</param>
    /// <returns>The builder for chaining.</returns>
    /// <exception cref="InvalidOperationException">The default zone is already configured.</exception>
    public HeadlessCloudflareSetupBuilder UseCachePurge(Action<CloudflareCachePurgerOptions> setupAction)
    {
        Argument.IsNotNull(setupAction);

        return _UseCachePurge(services =>
            services.Configure<CloudflareCachePurgerOptions, CloudflareCachePurgerOptionsValidator>(
                setupAction,
                CloudflareDefaults.DefaultCachePurgeSlot
            )
        );
    }

    /// <summary>
    /// Registers an unkeyed <see cref="ICloudflareCachePurger"/> for one zone, configuring
    /// <see cref="CloudflareCachePurgerOptions"/> through a delegate that can read services.
    /// </summary>
    /// <param name="setupAction">The delegate that configures the options.</param>
    /// <returns>The builder for chaining.</returns>
    /// <exception cref="InvalidOperationException">The default zone is already configured.</exception>
    public HeadlessCloudflareSetupBuilder UseCachePurge(
        Action<CloudflareCachePurgerOptions, IServiceProvider> setupAction
    )
    {
        Argument.IsNotNull(setupAction);

        return _UseCachePurge(services =>
            services.Configure<CloudflareCachePurgerOptions, CloudflareCachePurgerOptionsValidator>(
                setupAction,
                CloudflareDefaults.DefaultCachePurgeSlot
            )
        );
    }

    #endregion

    #region Named zones

    /// <summary>
    /// Adds a named zone, resolvable as a keyed <see cref="ICloudflareCachePurger"/> under <paramref name="name"/> or
    /// through <see cref="ICloudflareCachePurgerProvider"/>, binding <see cref="CloudflareCachePurgerOptions"/> from
    /// the <c>Headless:Cloudflare:CachePurge:{name}</c> configuration section. Named zones read only their own
    /// sub-section and never inherit values from the default section.
    /// </summary>
    /// <param name="name">The zone name.</param>
    /// <returns>The builder for chaining.</returns>
    /// <exception cref="ArgumentException"><paramref name="name"/> is null or whitespace.</exception>
    /// <exception cref="InvalidOperationException">A zone named <paramref name="name"/> is already configured.</exception>
    public HeadlessCloudflareSetupBuilder AddNamedZone(string name)
    {
        Argument.IsNotNullOrWhiteSpace(name);

        var sectionPath = ConfigurationPath.Combine(CloudflareCachePurgerOptions.SectionPath, name);

        return _AddNamedZone(name, (services, slot) =>
            services.Configure<CloudflareCachePurgerOptions, CloudflareCachePurgerOptionsValidator>(sectionPath, slot)
        );
    }

    /// <summary>
    /// Adds a named zone, resolvable as a keyed <see cref="ICloudflareCachePurger"/> under <paramref name="name"/> or
    /// through <see cref="ICloudflareCachePurgerProvider"/>, binding its options from configuration.
    /// </summary>
    /// <param name="name">The zone name.</param>
    /// <param name="configuration">The configuration section to bind.</param>
    /// <returns>The builder for chaining.</returns>
    /// <exception cref="InvalidOperationException">A zone named <paramref name="name"/> is already configured.</exception>
    public HeadlessCloudflareSetupBuilder AddNamedZone(string name, IConfiguration configuration)
    {
        Argument.IsNotNull(configuration);

        return _AddNamedZone(name, (services, slot) =>
            services.Configure<CloudflareCachePurgerOptions, CloudflareCachePurgerOptionsValidator>(configuration, slot)
        );
    }

    /// <summary>
    /// Adds a named zone, resolvable as a keyed <see cref="ICloudflareCachePurger"/> under <paramref name="name"/> or
    /// through <see cref="ICloudflareCachePurgerProvider"/>, configuring its options through a delegate.
    /// </summary>
    /// <param name="name">The zone name.</param>
    /// <param name="setupAction">The delegate that configures the options.</param>
    /// <returns>The builder for chaining.</returns>
    /// <exception cref="InvalidOperationException">A zone named <paramref name="name"/> is already configured.</exception>
    public HeadlessCloudflareSetupBuilder AddNamedZone(string name, Action<CloudflareCachePurgerOptions> setupAction)
    {
        Argument.IsNotNull(setupAction);

        return _AddNamedZone(name, (services, slot) =>
            services.Configure<CloudflareCachePurgerOptions, CloudflareCachePurgerOptionsValidator>(setupAction, slot)
        );
    }

    /// <summary>
    /// Adds a named zone, resolvable as a keyed <see cref="ICloudflareCachePurger"/> under <paramref name="name"/> or
    /// through <see cref="ICloudflareCachePurgerProvider"/>, configuring its options through a delegate that can read
    /// services.
    /// </summary>
    /// <param name="name">The zone name.</param>
    /// <param name="setupAction">The delegate that configures the options.</param>
    /// <returns>The builder for chaining.</returns>
    /// <exception cref="InvalidOperationException">A zone named <paramref name="name"/> is already configured.</exception>
    public HeadlessCloudflareSetupBuilder AddNamedZone(
        string name,
        Action<CloudflareCachePurgerOptions, IServiceProvider> setupAction
    )
    {
        Argument.IsNotNull(setupAction);

        return _AddNamedZone(name, (services, slot) =>
            services.Configure<CloudflareCachePurgerOptions, CloudflareCachePurgerOptionsValidator>(setupAction, slot)
        );
    }

    #endregion

    private HeadlessCloudflareSetupBuilder _UseIpRanges(Action<IServiceCollection> configureOptions)
    {
        if (HasIpRanges)
        {
            throw new InvalidOperationException(
                "The Cloudflare IP ranges are already configured. Call UseIpRanges once."
            );
        }

        HasIpRanges = true;
        Registrations.Add(services =>
        {
            configureOptions(services);
            _AddIpRangesCore(services);
        });

        return this;
    }

    private HeadlessCloudflareSetupBuilder _UseCachePurge(Action<IServiceCollection> configureOptions)
    {
        if (_hasDefaultZone)
        {
            throw new InvalidOperationException(
                "The default Cloudflare zone is already configured. Add every other zone with AddNamedZone(\"name\", …)."
            );
        }

        _hasDefaultZone = true;
        Registrations.Add(services =>
        {
            configureOptions(services);
            _AddCachePurgeHttpClient(services, CloudflareDefaults.DefaultCachePurgeSlot);
            services.AddSingleton<ICloudflareCachePurger>(sp =>
                _CreatePurger(sp, CloudflareDefaults.DefaultCachePurgeSlot)
            );
        });

        return this;
    }

    private HeadlessCloudflareSetupBuilder _AddNamedZone(
        string name,
        Action<IServiceCollection, string> configureOptions
    )
    {
        Argument.IsNotNullOrWhiteSpace(name);

        if (!_zoneNames.Add(name))
        {
            throw new InvalidOperationException($"A Cloudflare zone named '{name}' is already configured.");
        }

        var slot = CloudflareDefaults.NamedCachePurgeSlot(name);

        Registrations.Add(services =>
        {
            configureOptions(services, slot);
            _AddCachePurgeHttpClient(services, slot);
            services.AddKeyedSingleton<ICloudflareCachePurger>(name, (sp, _) => _CreatePurger(sp, slot));
        });

        return this;
    }

    private static void _AddIpRangesCore(IServiceCollection services)
    {
        services.TryAddSingleton<CloudflareIpRangeProvider>();
        services.TryAddSingleton<ICloudflareIpRangeProvider>(static sp =>
            sp.GetRequiredService<CloudflareIpRangeProvider>()
        );

        services
            .AddHttpClient(CloudflareDefaults.IpRangesHttpClientName, static (sp, client) =>
            {
                var options = sp.GetRequiredService<IOptions<CloudflareIpRangeOptions>>().Value;
                client.BaseAddress = CloudflareDefaults.BaseAddress(options.ApiBaseUrl);
                client.Timeout = Timeout.InfiniteTimeSpan;
                client.MaxResponseContentBufferSize = CloudflareDefaults.MaxResponseBytes;
            })
            // Reading the published list has no side effect.
            .AddEffectResilienceHandler(OutboundEffect.Safe);

        // Registered even when the refresh is off: the service then returns at once, and the options stay the one
        // switch instead of a registration-time branch that would read them before the host built.
        services.AddHostedService<CloudflareIpRangeRefreshService>();
    }

    private static void _AddCachePurgeHttpClient(IServiceCollection services, string slot)
    {
        services
            .AddHttpClient(slot, (sp, client) =>
            {
                var options = sp.GetRequiredService<IOptionsMonitor<CloudflareCachePurgerOptions>>().Get(slot);
                client.BaseAddress = CloudflareDefaults.BaseAddress(options.ApiBaseUrl);
                client.Timeout = Timeout.InfiniteTimeSpan;
                client.MaxResponseContentBufferSize = CloudflareDefaults.MaxResponseBytes;
            })
            // Purging the same entries twice leaves the cache as purging them once, so a re-sent request is safe.
            .AddEffectResilienceHandler(
                OutboundEffect.Safe,
                configureResilience: CloudflareCachePurgeResilience.Configure
            );
    }

    private static CloudflareCachePurger _CreatePurger(IServiceProvider sp, string slot) =>
        new(
            slot,
            sp.GetRequiredService<IOptionsMonitor<CloudflareCachePurgerOptions>>(),
            sp.GetRequiredService<IHttpClientFactory>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<CloudflareCachePurger>>()
        );
}
