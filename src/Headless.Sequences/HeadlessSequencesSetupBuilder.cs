// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Headless.Sequences;

/// <summary>
/// Configures sequences during <c>AddHeadlessSequences(setup =&gt; …)</c>: the numbering policies, and exactly
/// one provider chosen through a <c>Use…</c> call such as <c>UsePostgreSql</c>, <c>UseSqlServer</c>, or
/// <c>UseSqlite</c>.
/// </summary>
public sealed class HeadlessSequencesSetupBuilder
{
    internal HeadlessSequencesSetupBuilder(IServiceCollection services)
    {
        Services = Argument.IsNotNull(services);
    }

    internal IServiceCollection Services { get; }

    internal IList<ISequencesProviderOptionsExtension> Extensions { get; } = [];

    /// <summary>
    /// Binds <see cref="SequencesOptions" /> from the canonical <see cref="SequencesOptions.SectionPath" />
    /// (<c>Headless:Sequences</c>) configuration section.
    /// </summary>
    /// <remarks>
    /// Configuration cannot express <see cref="SequencePolicy.TimeZone" />, and a value for it is ignored. Set the zone
    /// in code with <see cref="DefaultPolicy" /> or <see cref="Policy" /> before this call, which then keeps it.
    /// </remarks>
    /// <returns>This builder to support method chaining.</returns>
    public HeadlessSequencesSetupBuilder ConfigureOptions()
    {
        _CopyPolicies();
        Services.AddOptions<SequencesOptions>().BindSection(SequencesOptions.SectionPath);

        return this;
    }

    /// <summary>Binds <see cref="SequencesOptions" /> from <paramref name="configuration" />.</summary>
    /// <remarks>
    /// Configuration cannot express <see cref="SequencePolicy.TimeZone" />, and a value for it is ignored. Set the zone
    /// in code with <see cref="DefaultPolicy" /> or <see cref="Policy" /> before this call, which then keeps it.
    /// </remarks>
    /// <param name="configuration">The configuration section to bind from.</param>
    /// <returns>This builder to support method chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="configuration" /> is <see langword="null" />.</exception>
    public HeadlessSequencesSetupBuilder ConfigureOptions(IConfiguration configuration)
    {
        Argument.IsNotNull(configuration);

        _CopyPolicies();
        Services.BindOptions<SequencesOptions>(configuration);

        return this;
    }

    /// <summary>
    /// Configures <see cref="SequencesOptions" />. Repeated calls run in call order against the same instance,
    /// so a later call overrides an earlier one.
    /// </summary>
    /// <param name="configure">A callback that mutates the options.</param>
    /// <returns>This builder to support method chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="configure" /> is <see langword="null" />.</exception>
    public HeadlessSequencesSetupBuilder ConfigureOptions(Action<SequencesOptions> configure)
    {
        Argument.IsNotNull(configure);

        Services.Configure(configure);

        return this;
    }

    /// <summary>Configures <see cref="SequencesOptions" /> with a delegate that can resolve services.</summary>
    /// <param name="configure">A callback that mutates the options using resolved services.</param>
    /// <returns>This builder to support method chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="configure" /> is <see langword="null" />.</exception>
    public HeadlessSequencesSetupBuilder ConfigureOptions(Action<SequencesOptions, IServiceProvider> configure)
    {
        Argument.IsNotNull(configure);

        Services.Configure(configure);

        return this;
    }

    /// <summary>Sets the policy of every counter name that has no policy of its own.</summary>
    /// <param name="policy">The default policy.</param>
    /// <returns>This builder to support method chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="policy" /> is <see langword="null" />.</exception>
    public HeadlessSequencesSetupBuilder DefaultPolicy(SequencePolicy policy)
    {
        Argument.IsNotNull(policy);

        return ConfigureOptions(options => options.DefaultPolicy = policy);
    }

    /// <summary>Sets the policy of one counter name, replacing any earlier policy for that name.</summary>
    /// <param name="name">The counter name, compared ordinally.</param>
    /// <param name="policy">The policy.</param>
    /// <returns>This builder to support method chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="name" /> is <see langword="null" />, or <paramref name="policy" /> is <see langword="null" />.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="name" /> is empty, whitespace, longer than <see cref="SequenceFieldLimits.NameMaxLength" />
    /// characters, or text some provider would not keep unchanged as a key.
    /// </exception>
    public HeadlessSequencesSetupBuilder Policy(string name, SequencePolicy policy)
    {
        Argument.IsNotNullOrWhiteSpace(name);
        Argument.HasMaxLength(name, SequenceFieldLimits.NameMaxLength);
        Argument.IsPortableKey(name);
        Argument.IsNotNull(policy);

        return ConfigureOptions(options => options.Policies[name] = policy);
    }

    /// <summary>
    /// Registers a provider extension whose services are added when setup completes. Called by provider
    /// packages' <c>Use…</c> members rather than by application code.
    /// </summary>
    /// <param name="extension">The provider extension.</param>
    /// <exception cref="ArgumentNullException"><paramref name="extension" /> is <see langword="null" />.</exception>
    public void RegisterExtension(ISequencesProviderOptionsExtension extension)
    {
        Argument.IsNotNull(extension);
        Extensions.Add(extension);
    }

    // Binding a section writes into the policy objects already stored. The application may still hold one, or use it
    // for several names, so give every name its own copy first. A missing policy stays missing, for validation to
    // report.
    private void _CopyPolicies()
    {
        Services.Configure<SequencesOptions>(static options =>
        {
            if (options.DefaultPolicy is { } defaultPolicy)
            {
                options.DefaultPolicy = defaultPolicy with { };
            }

            foreach (var (name, policy) in options.Policies.ToArray())
            {
                if (policy is not null)
                {
                    options.Policies[name] = policy with { };
                }
            }
        });
    }
}
