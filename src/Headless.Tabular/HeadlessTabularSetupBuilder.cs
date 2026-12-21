// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Jobs;
using Headless.Messaging;
using Headless.Tabular.Pipeline;
using Headless.Tabular.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Headless.Tabular;

/// <summary>Builder passed to <c>AddHeadlessTabular</c> to select the ledger provider, handlers, and confirm adapters.</summary>
[PublicAPI]
public sealed class HeadlessTabularSetupBuilder
{
    internal HeadlessTabularSetupBuilder(IServiceCollection services)
    {
        Services = services;
    }

    internal IServiceCollection Services { get; }

    internal List<ITabularProviderOptionsExtension> Extensions { get; } = [];

    internal Action<TabularOptions>? OptionsConfigurator { get; private set; }

    internal IConfiguration? OptionsConfiguration { get; private set; }

    internal Action<TabularStorageOptions>? StorageConfigurator { get; private set; }

    internal bool JobsConfirmEnabled { get; private set; }

    internal bool OutboxConfirmEnabled { get; private set; }

    /// <summary>Configures <see cref="TabularOptions" /> through a delegate.</summary>
    public HeadlessTabularSetupBuilder Configure(Action<TabularOptions> configure)
    {
        Argument.IsNotNull(configure);
        OptionsConfigurator += configure;
        return this;
    }

    /// <summary>Binds <see cref="TabularOptions" /> from a configuration section.</summary>
    public HeadlessTabularSetupBuilder Configure(IConfiguration configuration)
    {
        Argument.IsNotNull(configuration);
        OptionsConfiguration = configuration;
        return this;
    }

    /// <summary>Configures shared relational storage naming (<see cref="TabularStorageOptions" />).</summary>
    public HeadlessTabularSetupBuilder ConfigureStorage(Action<TabularStorageOptions> configure)
    {
        Argument.IsNotNull(configure);
        StorageConfigurator += configure;
        return this;
    }

    /// <summary>
    /// Registers a typed <see cref="ITabularImportHandler{TRow}" /> for <paramref name="importType" />.
    /// </summary>
    public HeadlessTabularSetupBuilder AddImportHandler<THandler, TRow>(string importType)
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
    /// Contributes the built-in Headless Jobs confirm and recurring expiry-sweep jobs (<c>tabular.import-confirm</c>
    /// and <c>tabular.import-sweep</c>). Inert unless the host also calls <c>AddHeadlessJobs</c>.
    /// </summary>
    public HeadlessTabularSetupBuilder UseJobsConfirm()
    {
        if (!JobsConfirmEnabled)
        {
            JobsConfirmEnabled = true;
            Services.ConfigureJobs(static jobs => jobs.AddModule<JobsModule>());
        }

        return this;
    }

    /// <summary>
    /// Contributes the built-in Headless Messaging outbox queue consumer (<c>tabular.import-confirm</c>). Inert unless
    /// the host also calls <c>AddHeadlessMessaging</c>.
    /// </summary>
    public HeadlessTabularSetupBuilder UseOutboxConfirm()
    {
        if (!OutboxConfirmEnabled)
        {
            OutboxConfirmEnabled = true;
            Services.ConfigureMessaging(static messaging =>
            {
                messaging.AddModule<MessagingModule>();
                messaging.Message<TabularImportConfirmArgs>(
                    TabularImportConfirmArgs.QueueName,
                    MessageLanes.Queue,
                    "1"
                );
            });
        }

        return this;
    }

    internal void RegisterExtension(ITabularProviderOptionsExtension extension)
    {
        Argument.IsNotNull(extension);
        Extensions.Add(extension);
    }
}
