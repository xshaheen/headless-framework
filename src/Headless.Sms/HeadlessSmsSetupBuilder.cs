// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.ComponentModel;
using Headless.Checks;
using Microsoft.Extensions.DependencyInjection;

namespace Headless.Sms;

/// <summary>
/// Configures the default and named SMS senders for <c>AddHeadlessSms</c>. Provider packages contribute
/// deferred service registrations into two slots: an optional default sender (at most one, the unkeyed
/// <see cref="ISmsSender"/>) and named instances (unlimited, unique names, resolved as keyed
/// <see cref="ISmsSender"/> services or through <see cref="ISmsSenderProvider"/>). Nothing is registered
/// into <see cref="Services"/> until the setup gates pass; contributions are queued only.
/// </summary>
/// <remarks>
/// SMS has no shared, cross-provider feature options, so the builder is provider-selection-only and carries
/// no <c>ConfigureOptions</c> overloads. Each provider binds its own options inside its <c>Use*</c> member.
/// </remarks>
[PublicAPI]
public sealed class HeadlessSmsSetupBuilder
{
    private readonly HashSet<string> _instanceNames = [with(StringComparer.Ordinal)];

    internal HeadlessSmsSetupBuilder(IServiceCollection services)
    {
        Services = Argument.IsNotNull(services);
    }

    internal IServiceCollection Services { get; }

    internal IReadOnlySet<string> InstanceNames => _instanceNames;

    internal List<Action<IServiceCollection>> DefaultExtensions { get; } = [];

    internal List<(string Name, Action<IServiceCollection> Action)> NamedExtensions { get; } = [];

    /// <summary>
    /// Queues the default (unkeyed) SMS sender contribution. Each default <c>Use*</c> extension calls this
    /// internally; it is not intended for direct use by application code.
    /// </summary>
    /// <param name="action">The delegate that registers provider services.</param>
    /// <exception cref="ArgumentNullException"><paramref name="action"/> is <see langword="null"/>.</exception>
    [EditorBrowsable(EditorBrowsableState.Never)] // provider-package plumbing, not an application-code API
    public void RegisterDefaultProvider(Action<IServiceCollection> action)
    {
        Argument.IsNotNull(action);

        DefaultExtensions.Add(action);
    }

    /// <summary>
    /// Adds an independently configured named SMS sender, resolvable as a keyed <see cref="ISmsSender"/>
    /// service or through <see cref="ISmsSenderProvider"/>. Named instances never touch the default
    /// (unkeyed) <see cref="ISmsSender"/>.
    /// </summary>
    /// <param name="name">The sender instance name. Must be non-empty and unique within this setup.</param>
    /// <param name="configure">A delegate that selects exactly one provider for the instance.</param>
    /// <returns>The builder instance.</returns>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="name"/> or <paramref name="configure"/> is <see langword="null"/>.
    /// </exception>
    /// <exception cref="ArgumentException"><paramref name="name"/> is empty or contains only white space.</exception>
    /// <exception cref="InvalidOperationException">
    /// <paramref name="name"/> is already configured, or the configuration delegate selects zero or more
    /// than one provider.
    /// </exception>
    public HeadlessSmsSetupBuilder AddNamed(string name, Action<HeadlessSmsInstanceBuilder> configure)
    {
        Argument.IsNotNullOrWhiteSpace(name);
        Argument.IsNotNull(configure);

        if (!_instanceNames.Add(name))
        {
            throw new InvalidOperationException($"A named SMS sender '{name}' is already configured.");
        }

        var instance = new HeadlessSmsInstanceBuilder(name);
        configure(instance);

        if (instance.Action is null)
        {
            throw new InvalidOperationException(
                $"Named SMS sender '{name}' requires exactly one provider. "
                    + "Call one of `UseAwsSns`, `UseCequens`, `UseConnekio`, `UseDevelopment`, `UseInfobip`, "
                    + "`UseNoop`, `UseTwilio`, `UseVictoryLink`, or `UseVodafone`."
            );
        }

        NamedExtensions.Add((name, instance.Action));

        return this;
    }
}
