// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;
using Headless.Hosting.Schema;
using Headless.Sql;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Headless.Notifications;

/// <summary>
/// Registers a relational notification ledger provider: options + validators, schema contribution, and the shared
/// <see cref="RelationalNotificationLedgerStore"/>.
/// </summary>
internal sealed class RelationalNotificationsProviderExtension<TOptions, TOptionsValidator, TStorageValidator>
    : INotificationsProviderOptionsExtension
    where TOptions : RelationalNotificationsOptions
    where TOptionsValidator : class, IValidator<TOptions>
    where TStorageValidator : class, IValidator<NotificationsStorageOptions>
{
    private readonly RelationalNotificationsProvider _provider;
    private readonly IConfiguration? _configuration;
    private readonly Action<TOptions>? _configure;
    private readonly Action<TOptions, IServiceProvider>? _configureWithServices;

    public RelationalNotificationsProviderExtension(
        RelationalNotificationsProvider provider,
        IConfiguration configuration
    )
    {
        _provider = provider;
        _configuration = configuration;
    }

    public RelationalNotificationsProviderExtension(
        RelationalNotificationsProvider provider,
        Action<TOptions> configure
    )
    {
        _provider = provider;
        _configure = configure;
    }

    public RelationalNotificationsProviderExtension(
        RelationalNotificationsProvider provider,
        Action<TOptions, IServiceProvider> configure
    )
    {
        _provider = provider;
        _configureWithServices = configure;
    }

    public void AddServices(IServiceCollection services)
    {
        if (_configuration is not null)
        {
            services.Configure<TOptions, TOptionsValidator>(_configuration);
        }
        else if (_configure is not null)
        {
            services.Configure<TOptions, TOptionsValidator>(_configure);
        }
        else
        {
            services.Configure<TOptions, TOptionsValidator>(_configureWithServices);
        }

        services.AddOptions<NotificationsStorageOptions, TStorageValidator>();

        _provider.AddUnitOfWork(services);

        var provider = _provider;

        services.TryAddSingleton(sp =>
        {
            var options = sp.GetRequiredService<IOptions<TOptions>>().Value;
            var schema = sp.GetRequiredService<IOptions<NotificationsStorageOptions>>().Value.Schema;

            var table = new NotificationLedgerTable(provider.Dialect, schema);

            return new RelationalNotificationsStorage(
                provider.Dialect,
                provider.PackageName,
                () => options.CreateConnection(provider.Dialect),
                options.CommandTimeoutSeconds,
                table,
                provider.ReferenceSeekSource?.Invoke(table)
            );
        });

        services.AddHeadlessSchemaContribution(sp =>
            provider.SchemaContribution(
                sp.GetRequiredService<IOptions<TOptions>>().Value,
                sp.GetRequiredService<IOptions<NotificationsStorageOptions>>().Value
            )
        );

        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<INotificationLedgerStore, RelationalNotificationLedgerStore>();
    }
}

/// <summary>Engine-specific metadata supplied by PostgreSQL and SQL Server provider packages.</summary>
internal sealed record RelationalNotificationsProvider(
    ISqlDialect Dialect,
    string PackageName,
    Action<IServiceCollection> AddUnitOfWork,
    Func<RelationalNotificationsOptions, NotificationsStorageOptions, SchemaContribution> SchemaContribution,
    Func<NotificationLedgerTable, string>? ReferenceSeekSource = null
);
