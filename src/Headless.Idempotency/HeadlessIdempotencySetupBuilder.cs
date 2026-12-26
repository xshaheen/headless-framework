// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Headless.Idempotency;

/// <summary>
/// Configures durable idempotency during <c>AddHeadlessIdempotency(setup =&gt; …)</c>: the admission defaults and purge
/// schedule, the storage schema, and exactly one provider chosen through a <c>Use…</c> call such as
/// <c>UseCache</c>, <c>UseInMemory</c>, <c>UsePostgreSql</c>, or <c>UseSqlServer</c>.
/// </summary>
[PublicAPI]
public sealed class HeadlessIdempotencySetupBuilder
{
    internal HeadlessIdempotencySetupBuilder(IServiceCollection services)
    {
        Services = Argument.IsNotNull(services);
    }

    internal IServiceCollection Services { get; }

    internal IList<IIdempotencyProviderOptionsExtension> Extensions { get; } = [];

    /// <summary>
    /// Binds <see cref="IdempotentOperationsOptions" /> from the canonical
    /// <see cref="IdempotentOperationsOptions.SectionPath" /> (<c>Headless:Idempotency</c>) configuration section.
    /// </summary>
    /// <returns>This builder, to allow chaining.</returns>
    public HeadlessIdempotencySetupBuilder ConfigureOptions()
    {
        Services.AddOptions<IdempotentOperationsOptions>().BindSection(IdempotentOperationsOptions.SectionPath);

        return this;
    }

    /// <summary>
    /// Binds <see cref="IdempotentOperationsOptions" /> from <paramref name="configuration" />.
    /// </summary>
    /// <param name="configuration">The configuration section to bind from.</param>
    /// <returns>This builder, to allow chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="configuration" /> is <see langword="null" />.</exception>
    public HeadlessIdempotencySetupBuilder ConfigureOptions(IConfiguration configuration)
    {
        Argument.IsNotNull(configuration);

        Services.BindOptions<IdempotentOperationsOptions>(configuration);

        return this;
    }

    /// <summary>
    /// Configures <see cref="IdempotentOperationsOptions" />. Repeated calls run in call order against the same
    /// instance, so a later call overrides an earlier one.
    /// </summary>
    /// <param name="configure">Delegate that mutates the options.</param>
    /// <returns>This builder, to allow chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="configure" /> is <see langword="null" />.</exception>
    public HeadlessIdempotencySetupBuilder ConfigureOptions(Action<IdempotentOperationsOptions> configure)
    {
        Argument.IsNotNull(configure);

        Services.Configure(configure);

        return this;
    }

    /// <summary>
    /// Configures <see cref="IdempotentOperationsOptions" /> with a delegate that can resolve services.
    /// </summary>
    /// <param name="configure">Delegate that mutates the options using the service provider.</param>
    /// <returns>This builder, to allow chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="configure" /> is <see langword="null" />.</exception>
    public HeadlessIdempotencySetupBuilder ConfigureOptions(
        Action<IdempotentOperationsOptions, IServiceProvider> configure
    )
    {
        Argument.IsNotNull(configure);

        Services.Configure(configure);

        return this;
    }

    /// <summary>Configures <see cref="IdempotencyStorageOptions" />, the schema the record table lives in.</summary>
    /// <param name="configure">Delegate that mutates the storage options.</param>
    /// <returns>This builder, to allow chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="configure" /> is <see langword="null" />.</exception>
    public HeadlessIdempotencySetupBuilder ConfigureStorage(Action<IdempotencyStorageOptions> configure)
    {
        Argument.IsNotNull(configure);

        // No validator here: the selected provider attaches the one that knows its dialect, so the same schema
        // string is checked against PostgreSQL or SQL Server identifier rules, never both.
        Services.Configure(configure);

        return this;
    }

    /// <summary>
    /// Binds <see cref="IdempotencyStorageOptions" /> from the canonical
    /// <see cref="IdempotencyStorageOptions.SectionPath" /> (<c>Headless:Idempotency:Storage</c>) configuration
    /// section.
    /// </summary>
    /// <returns>This builder, to allow chaining.</returns>
    public HeadlessIdempotencySetupBuilder ConfigureStorage()
    {
        Services.AddOptions<IdempotencyStorageOptions>().BindSection(IdempotencyStorageOptions.SectionPath);

        return this;
    }

    /// <summary>
    /// Binds <see cref="IdempotencyStorageOptions" /> from <paramref name="configuration" />; pass the
    /// <c>Headless:Idempotency:Storage</c> section to bind <c>Headless:Idempotency:Storage:Schema</c>.
    /// </summary>
    /// <param name="configuration">The configuration section to bind from.</param>
    /// <returns>This builder, to allow chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="configuration" /> is <see langword="null" />.</exception>
    public HeadlessIdempotencySetupBuilder ConfigureStorage(IConfiguration configuration)
    {
        Argument.IsNotNull(configuration);

        Services.BindOptions<IdempotencyStorageOptions>(configuration);

        return this;
    }

    /// <summary>
    /// Registers a provider extension whose services are added when setup completes. Called by provider packages'
    /// <c>Use…</c> members rather than by application code.
    /// </summary>
    /// <param name="extension">The provider extension.</param>
    /// <exception cref="ArgumentNullException"><paramref name="extension" /> is <see langword="null" />.</exception>
    public void RegisterExtension(IIdempotencyProviderOptionsExtension extension)
    {
        Argument.IsNotNull(extension);
        Extensions.Add(extension);
    }
}
