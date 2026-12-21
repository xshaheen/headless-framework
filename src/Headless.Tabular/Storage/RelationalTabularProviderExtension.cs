// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using FluentValidation;
using Headless.Hosting.Schema;
using Headless.Sql;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Headless.Tabular.Storage;

internal sealed class RelationalTabularProviderExtension<TOptions, TOptionsValidator, TStorageValidator>
    : ITabularProviderOptionsExtension
    where TOptions : RelationalTabularOptions
    where TOptionsValidator : class, IValidator<TOptions>
    where TStorageValidator : class, IValidator<TabularStorageOptions>
{
    private readonly RelationalTabularProvider _provider;
    private readonly IConfiguration? _configuration;
    private readonly Action<TOptions>? _configure;
    private readonly Action<TOptions, IServiceProvider>? _configureWithServices;

    public RelationalTabularProviderExtension(RelationalTabularProvider provider, IConfiguration configuration)
    {
        _provider = provider;
        _configuration = configuration;
    }

    public RelationalTabularProviderExtension(RelationalTabularProvider provider, Action<TOptions> configure)
    {
        _provider = provider;
        _configure = configure;
    }

    public RelationalTabularProviderExtension(
        RelationalTabularProvider provider,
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

        services.AddOptions<TabularStorageOptions, TStorageValidator>();
        _provider.AddUnitOfWork(services);

        var provider = _provider;

        services.TryAddSingleton(sp =>
        {
            var options = sp.GetRequiredService<IOptions<TOptions>>().Value;
            var schema = sp.GetRequiredService<IOptions<TabularStorageOptions>>().Value.Schema;

            return new RelationalTabularStorage(
                provider.Dialect,
                provider.PackageName,
                options.ConnectionString,
                options.CommandTimeoutSeconds,
                new TabularImportRunTable(provider.Dialect, schema)
            );
        });

        services.AddHeadlessSchemaContribution(sp =>
            provider.SchemaContribution(
                sp.GetRequiredService<IOptions<TOptions>>().Value,
                sp.GetRequiredService<IOptions<TabularStorageOptions>>().Value
            )
        );

        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<ITabularImportStore, RelationalTabularImportStore>();
    }
}

/// <summary>Provider registration hook implemented by InMemory, PostgreSQL, and SQL Server tabular packages.</summary>
internal interface ITabularProviderOptionsExtension
{
    void AddServices(IServiceCollection services);
}

internal sealed class RelationalTabularStorage(
    ISqlDialect dialect,
    string packageName,
    string connectionString,
    int commandTimeoutSeconds,
    TabularImportRunTable table
)
{
    public ISqlDialect Dialect { get; } = dialect;
    public string PackageName { get; } = packageName;
    public string ConnectionString { get; } = connectionString;
    public int CommandTimeoutSeconds { get; } = commandTimeoutSeconds;
    public TabularImportRunTable Table { get; } = table;

    public DbConnection CreateConnection() => Dialect.CreateConnection(ConnectionString);
}

internal sealed record RelationalTabularProvider(
    ISqlDialect Dialect,
    string PackageName,
    Action<IServiceCollection> AddUnitOfWork,
    Func<RelationalTabularOptions, TabularStorageOptions, SchemaContribution> SchemaContribution
);
