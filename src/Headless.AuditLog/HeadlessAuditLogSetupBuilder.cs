// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Headless.AuditLog;

/// <summary>
/// Fluent builder for configuring the audit log and its storage provider during
/// <c>AddHeadlessAuditLog(setup =&gt; …)</c>. Accepts exactly one <c>Use…</c> extension call
/// (e.g., <c>UseEntityFramework</c>, <c>UsePostgreSql</c>, <c>UseSqlServer</c>) that selects
/// and wires the storage backend.
/// </summary>
[PublicAPI]
public sealed class HeadlessAuditLogSetupBuilder
{
    internal HeadlessAuditLogSetupBuilder(IServiceCollection services)
    {
        Services = Argument.IsNotNull(services);
    }

    internal IServiceCollection Services { get; }

    internal IList<IAuditLogStorageOptionsExtension> Extensions { get; } = [];

    internal IList<Action<IServiceCollection, IAuditLogStorageOptionsExtension>> PostStorageActions { get; } = [];

    /// <summary>
    /// Binds the cross-cutting <see cref="AuditLogOptions"/> from the canonical
    /// <see cref="SetupAuditLog.OptionsSectionPath"/> (<c>Headless:AuditLog</c>) configuration section.
    /// </summary>
    /// <returns>This builder, to allow chaining.</returns>
    public HeadlessAuditLogSetupBuilder ConfigureOptions()
    {
        Services.AddOptions<AuditLogOptions>().BindSection(SetupAuditLog.OptionsSectionPath);

        return this;
    }

    /// <summary>
    /// Binds the cross-cutting <see cref="AuditLogOptions"/> from <paramref name="configuration"/>.
    /// Repeated calls compose in registration order with the delegate overloads.
    /// </summary>
    /// <param name="configuration">The configuration section to bind from.</param>
    /// <returns>This builder, to allow chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="configuration"/> is <see langword="null"/>.</exception>
    public HeadlessAuditLogSetupBuilder ConfigureOptions(IConfiguration configuration)
    {
        Argument.IsNotNull(configuration);

        Services.BindOptions<AuditLogOptions>(configuration);

        return this;
    }

    /// <summary>
    /// Configure the cross-cutting <see cref="AuditLogOptions"/> (capture strategy, etc.).
    /// Repeated calls compose: each registered delegate runs in registration order against the
    /// same <see cref="AuditLogOptions"/> instance, so later calls can override earlier values.
    /// </summary>
    public HeadlessAuditLogSetupBuilder ConfigureOptions(Action<AuditLogOptions> configure)
    {
        Argument.IsNotNull(configure);

        Services.Configure(configure);

        return this;
    }

    /// <summary>
    /// Configure the cross-cutting <see cref="AuditLogOptions"/> with access to the resolved
    /// <see cref="IServiceProvider"/>.
    /// </summary>
    /// <param name="configure">Delegate that mutates the options using resolved services.</param>
    /// <returns>This builder, to allow chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="configure"/> is <see langword="null"/>.</exception>
    public HeadlessAuditLogSetupBuilder ConfigureOptions(Action<AuditLogOptions, IServiceProvider> configure)
    {
        Argument.IsNotNull(configure);

        Services.Configure(configure);

        return this;
    }

    /// <summary>
    /// Binds the shared <see cref="AuditLogStorageOptions"/> from the canonical
    /// <see cref="AuditLogStorageOptions.SectionPath"/> (<c>Headless:AuditLog:Storage</c>) configuration section.
    /// </summary>
    /// <returns>This builder, to allow chaining.</returns>
    public HeadlessAuditLogSetupBuilder ConfigureStorage()
    {
        Services.AddOptions<AuditLogStorageOptions>().BindSection(AuditLogStorageOptions.SectionPath);

        return this;
    }

    /// <summary>
    /// Configures shared storage options (schema, table name, JSON column type, <c>CreatedAt</c>
    /// column type, and startup initialization behavior). Repeated calls compose in registration order.
    /// </summary>
    /// <param name="configure">Delegate that mutates the shared storage options.</param>
    /// <exception cref="ArgumentNullException"><paramref name="configure"/> is <see langword="null"/>.</exception>
    public HeadlessAuditLogSetupBuilder ConfigureStorage(Action<AuditLogStorageOptions> configure)
    {
        Argument.IsNotNull(configure);

        Services.Configure(configure);

        return this;
    }

    /// <summary>
    /// Binds the shared <see cref="AuditLogStorageOptions"/> from <paramref name="configuration"/>; pass the
    /// <c>Headless:AuditLog:Storage</c> section. Repeated calls compose in call order with the delegate overload.
    /// </summary>
    /// <param name="configuration">The configuration section to bind from.</param>
    /// <returns>This builder, to allow chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="configuration"/> is <see langword="null"/>.</exception>
    public HeadlessAuditLogSetupBuilder ConfigureStorage(IConfiguration configuration)
    {
        Argument.IsNotNull(configuration);

        Services.BindOptions<AuditLogStorageOptions>(configuration);

        return this;
    }

    /// <summary>
    /// Binds <see cref="AuditLogRetentionOptions"/> from the canonical
    /// <see cref="AuditLogRetentionOptions.SectionPath"/> (<c>Headless:AuditLog:Retention</c>) configuration section.
    /// </summary>
    /// <returns>This builder, to allow chaining.</returns>
    public HeadlessAuditLogSetupBuilder ConfigureRetention()
    {
        Services.AddOptions<AuditLogRetentionOptions>().BindSection(AuditLogRetentionOptions.SectionPath);

        return this;
    }

    /// <summary>
    /// Binds <see cref="AuditLogRetentionOptions"/> from <paramref name="configuration"/>; pass the
    /// <c>Headless:AuditLog:Retention</c> section. Repeated calls compose in registration order with the delegate
    /// overloads.
    /// </summary>
    /// <param name="configuration">The configuration section to bind from.</param>
    /// <returns>This builder, to allow chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="configuration"/> is <see langword="null"/>.</exception>
    public HeadlessAuditLogSetupBuilder ConfigureRetention(IConfiguration configuration)
    {
        Argument.IsNotNull(configuration);

        Services.BindOptions<AuditLogRetentionOptions>(configuration);

        return this;
    }

    /// <summary>
    /// Configures <see cref="AuditLogRetentionOptions"/> for scheduled audit-log purging. Repeated calls compose in
    /// registration order.
    /// </summary>
    /// <param name="configure">Delegate that mutates the retention options.</param>
    /// <returns>This builder, to allow chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="configure"/> is <see langword="null"/>.</exception>
    public HeadlessAuditLogSetupBuilder ConfigureRetention(Action<AuditLogRetentionOptions> configure)
    {
        Argument.IsNotNull(configure);

        Services.Configure(configure);

        return this;
    }

    /// <summary>
    /// Configures <see cref="AuditLogRetentionOptions"/> with access to the resolved <see cref="IServiceProvider"/>.
    /// </summary>
    /// <param name="configure">Delegate that mutates the retention options using resolved services.</param>
    /// <returns>This builder, to allow chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="configure"/> is <see langword="null"/>.</exception>
    public HeadlessAuditLogSetupBuilder ConfigureRetention(Action<AuditLogRetentionOptions, IServiceProvider> configure)
    {
        Argument.IsNotNull(configure);

        Services.Configure(configure);

        return this;
    }

    /// <summary>
    /// Registers a storage-provider extension that contributes services to the DI container
    /// when the setup builder is committed. Typically called by provider packages
    /// (e.g., <c>UseEntityFramework</c>, <c>UsePostgreSql</c>) rather than end consumers.
    /// </summary>
    /// <param name="extension">The extension to register.</param>
    /// <exception cref="ArgumentNullException"><paramref name="extension"/> is <see langword="null"/>.</exception>
    public void RegisterExtension(IAuditLogStorageOptionsExtension extension)
    {
        Argument.IsNotNull(extension);
        Extensions.Add(extension);
    }
}
