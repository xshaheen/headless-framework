// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Hosting;
using Headless.Jobs;
using Headless.Messaging;
using Headless.Tabular.Pipeline;
using Headless.Tabular.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Headless.Tabular;

/// <summary>Builder passed to <c>AddHeadlessTabularImports</c> to select the ledger provider, handlers, and confirm adapters.</summary>
public sealed class HeadlessTabularImportsSetupBuilder
{
    internal HeadlessTabularImportsSetupBuilder(IServiceCollection services)
    {
        Services = services;
    }

    internal IServiceCollection Services { get; }

    internal List<ITabularProviderOptionsExtension> Extensions { get; } = [];

    internal Action<TabularOptions>? FormatOptionsConfigurator { get; private set; }

    internal Action<TabularStorageOptions>? StorageConfigurator { get; private set; }

    internal bool JobsConfirmEnabled { get; private set; }

    internal bool OutboxConfirmEnabled { get; private set; }

    /// <summary>
    /// Binds <see cref="TabularImportsOptions" /> from the canonical <see cref="TabularImportsOptions.SectionPath" />
    /// (<c>Headless:Tabular:Imports</c>) configuration section.
    /// </summary>
    /// <returns>This builder, to allow chaining.</returns>
    public HeadlessTabularImportsSetupBuilder ConfigureOptions()
    {
        Services.AddOptions<TabularImportsOptions>().BindSection(TabularImportsOptions.SectionPath);

        return this;
    }

    /// <summary>Binds <see cref="TabularImportsOptions" /> from <paramref name="configuration" />.</summary>
    /// <param name="configuration">The configuration section to bind from.</param>
    /// <returns>This builder, to allow chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="configuration" /> is <see langword="null" />.</exception>
    public HeadlessTabularImportsSetupBuilder ConfigureOptions(IConfiguration configuration)
    {
        Argument.IsNotNull(configuration);

        Services.BindOptions<TabularImportsOptions>(configuration);

        return this;
    }

    /// <summary>
    /// Configures <see cref="TabularImportsOptions" />. Repeated calls run in call order against the same instance,
    /// so a later call overrides an earlier one.
    /// </summary>
    /// <param name="configure">Delegate that mutates the options.</param>
    /// <returns>This builder, to allow chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="configure" /> is <see langword="null" />.</exception>
    public HeadlessTabularImportsSetupBuilder ConfigureOptions(Action<TabularImportsOptions> configure)
    {
        Argument.IsNotNull(configure);

        Services.Configure(configure);

        return this;
    }

    /// <summary>Configures <see cref="TabularImportsOptions" /> with a delegate that can resolve services.</summary>
    /// <param name="configure">Delegate that mutates the options using the service provider.</param>
    /// <returns>This builder, to allow chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="configure" /> is <see langword="null" />.</exception>
    public HeadlessTabularImportsSetupBuilder ConfigureOptions(
        Action<TabularImportsOptions, IServiceProvider> configure
    )
    {
        Argument.IsNotNull(configure);

        Services.Configure(configure);

        return this;
    }

    /// <summary>Configures underlying format guard limits (<see cref="TabularOptions" />).</summary>
    public HeadlessTabularImportsSetupBuilder ConfigureFormats(Action<TabularOptions> configure)
    {
        Argument.IsNotNull(configure);
        FormatOptionsConfigurator += configure;
        return this;
    }

    /// <summary>Configures shared relational storage naming (<see cref="TabularStorageOptions" />).</summary>
    public HeadlessTabularImportsSetupBuilder ConfigureStorage(Action<TabularStorageOptions> configure)
    {
        Argument.IsNotNull(configure);
        StorageConfigurator += configure;
        return this;
    }

    /// <summary>
    /// Registers a typed <see cref="ITabularImportHandler{TRow}" /> for <paramref name="importType" />.
    /// </summary>
    public HeadlessTabularImportsSetupBuilder AddImportHandler<THandler, TRow>(string importType)
        where THandler : class, ITabularImportHandler<TRow>
    {
        TabularRequestResolver.ValidateImportType(importType);

        Services.TryAddScoped<THandler>();
        Services.AddSingleton<ITabularImportHandlerAdapter>(
            new TabularImportHandlerAdapter<THandler, TRow>(importType)
        );
        return this;
    }

    /// <summary>
    /// Registers a host-wide <see cref="ITabularImportExecutionHook" /> invoked around confirm execution and upon
    /// terminal completion or failure of tabular import runs.
    /// </summary>
    public HeadlessTabularImportsSetupBuilder AddExecutionHook<THook>()
        where THook : class, ITabularImportExecutionHook
    {
        Services.TryAddEnumerable(ServiceDescriptor.Scoped<ITabularImportExecutionHook, THook>());
        return this;
    }

    /// <summary>
    /// Contributes the built-in Headless Jobs confirm and recurring expiry-sweep jobs (<c>tabular.import-confirm</c>
    /// and <c>tabular.import-sweep</c>). The host also calls <c>AddHeadlessJobs</c>; without it the start fails.
    /// </summary>
    public HeadlessTabularImportsSetupBuilder UseJobsConfirm()
    {
        if (!JobsConfirmEnabled)
        {
            JobsConfirmEnabled = true;
            // Only the jobs of the package's module. AddModule would record everything else the module holds too, and a
            // host that never chose that feature would not start.
            Services.ConfigureJobs(static jobs => jobs.AddModule<TabularImportsModule>());
        }

        return this;
    }

    /// <summary>
    /// Contributes the built-in Headless Messaging outbox queue consumer (<c>tabular.import-confirm</c>). Needs
    /// <c>AddHeadlessMessaging</c>, before or after this call; a host without it fails to start.
    /// </summary>
    public HeadlessTabularImportsSetupBuilder UseOutboxConfirm()
    {
        if (!OutboxConfirmEnabled)
        {
            OutboxConfirmEnabled = true;
            Services.ConfigureMessaging(static messaging =>
                messaging.Message(TabularImportTopics.Confirm, MessageLanes.Queue, "1")
            );
            GeneratedConsumers.Record<TabularImportsModule>(Services);
        }

        return this;
    }

    internal void RegisterExtension(ITabularProviderOptionsExtension extension)
    {
        Argument.IsNotNull(extension);
        Extensions.Add(extension);
    }
}
