// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using FluentValidation;
using Headless.Hosting.Schema;
using Headless.Sql;
using Headless.UnitOfWork;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Headless.Idempotency;

/// <summary>
/// Registers a relational provider: its options and validators, the one relational record store over its dialect, and
/// its schema contribution.
/// </summary>
internal sealed class RelationalIdempotencyProviderExtension<TOptions, TOptionsValidator, TStorageValidator>
    : IIdempotencyProviderOptionsExtension
    where TOptions : RelationalIdempotencyOptions
    where TOptionsValidator : class, IValidator<TOptions>
    where TStorageValidator : class, IValidator<IdempotencyStorageOptions>
{
    private readonly RelationalIdempotencyProvider _provider;
    private readonly IConfiguration? _configuration;
    private readonly Action<TOptions>? _configure;
    private readonly Action<TOptions, IServiceProvider>? _configureWithServices;
    private readonly string? _sectionPath;

    public RelationalIdempotencyProviderExtension(RelationalIdempotencyProvider provider, IConfiguration configuration)
    {
        _provider = provider;
        _configuration = configuration;
    }

    public RelationalIdempotencyProviderExtension(RelationalIdempotencyProvider provider, Action<TOptions> configure)
    {
        _provider = provider;
        _configure = configure;
    }

    public RelationalIdempotencyProviderExtension(
        RelationalIdempotencyProvider provider,
        Action<TOptions, IServiceProvider> configure,
        string? sectionPath = null
    )
    {
        _provider = provider;
        _configureWithServices = configure;
        _sectionPath = sectionPath;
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

            if (_sectionPath is not null)
            {
                services.TrackOptionsConfigurationSection<TOptions>(_sectionPath);
            }
        }

        services.AddOptions<IdempotencyStorageOptions, TStorageValidator>();

        // Autonomous calls begin owned units through the unit-of-work factory, and enlisted calls reach the store
        // through unit.Idempotency, so the factory must exist whether or not the host registered it.
        _provider.AddUnitOfWork(services);

        var provider = _provider;

        services.TryAddSingleton(sp =>
        {
            var options = sp.GetRequiredService<IOptions<TOptions>>().Value;
            var schema = sp.GetRequiredService<IOptions<IdempotencyStorageOptions>>().Value.Schema;

            return new RelationalIdempotencyStorage(
                provider.Dialect,
                provider.PackageName,
                options.ConnectionString,
                options.CommandTimeoutSeconds,
                new IdempotencyTable(provider.Dialect, schema),
                provider.BeginOwnedUnit,
                provider.ByteLengthFunction,
                provider.EnlistedAdmissionRefusal,
                () => options.CreateConnection(provider.Dialect)
            );
        });

        // The contribution factory reads options at first resolution, so configured names reach the steps.
        services.AddHeadlessSchemaContribution(sp =>
            provider.SchemaContribution(
                sp.GetRequiredService<IOptions<TOptions>>().Value,
                sp.GetRequiredService<IOptions<IdempotencyStorageOptions>>().Value
            )
        );
        // The store waits between deadlock retries on this clock.
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IIdempotencyRecordStore, RelationalIdempotencyRecordStore>();
    }
}

/// <summary>What differs between relational providers: the dialect and the unit-of-work entry for its connections.</summary>
/// <param name="Dialect">The provider's dialect.</param>
/// <param name="PackageName">The provider package's name, for messages.</param>
/// <param name="BeginOwnedUnit">Begins an owned unit at READ COMMITTED on a connection of the dialect.</param>
/// <param name="AddUnitOfWork">The provider's unit-of-work registration.</param>
/// <param name="SchemaContribution">
/// Builds the provider's schema contribution (its DDL, in its dialect) for the schema runner from the bound options.
/// </param>
/// <param name="ByteLengthFunction">
/// The engine's function that measures a binary column in bytes, so inspection reports a stored result's size without
/// reading it.
/// </param>
/// <param name="EnlistedAdmissionRefusal">
/// Why the provider refuses an admission inside a caller's unit, or <see langword="null" /> when it accepts one.
/// </param>
internal sealed record RelationalIdempotencyProvider(
    ISqlDialect Dialect,
    string PackageName,
    Func<IUnitOfWorkFactory, DbConnection, CancellationToken, ValueTask<IUnitOfWork>> BeginOwnedUnit,
    Action<IServiceCollection> AddUnitOfWork,
    Func<RelationalIdempotencyOptions, IdempotencyStorageOptions, SchemaContribution> SchemaContribution,
    string ByteLengthFunction,
    string? EnlistedAdmissionRefusal = null
);
