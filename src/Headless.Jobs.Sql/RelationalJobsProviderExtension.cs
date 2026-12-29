// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using FluentValidation;
using Headless.Caching;
using Headless.Hosting;
using Headless.Hosting.Schema;
using Headless.Sql;
using Headless.UnitOfWork;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Headless.Jobs;

/// <summary>Registers one raw-SQL provider as the host's durable job store.</summary>
internal sealed class RelationalJobsProviderExtension<
    [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor)] TOptions,
    [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TOptionsValidator,
    [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TStorageValidator
>
    where TOptions : RelationalJobsOptions
    where TOptionsValidator : class, IValidator<TOptions>
    where TStorageValidator : class, IValidator<JobsStorageOptions>
{
    private readonly RelationalJobsProvider _provider;
    private readonly IConfiguration? _configuration;
    private readonly Action<TOptions>? _configure;
    private readonly Action<TOptions, IServiceProvider>? _configureWithServices;
    private readonly string? _sectionPath;

    [RequiresUnreferencedCode(
        "Binding configuration reflects over the bound type, and trimming can remove the members it sets."
    )]
    [RequiresDynamicCode(
        "Binding configuration to a generic or collection type can require code generated at runtime."
    )]
    public RelationalJobsProviderExtension(RelationalJobsProvider provider, IConfiguration configuration)
    {
        _provider = provider;
        _configuration = configuration;
    }

    public RelationalJobsProviderExtension(RelationalJobsProvider provider, Action<TOptions> configure)
    {
        _provider = provider;
        _configure = configure;
    }

    public RelationalJobsProviderExtension(
        RelationalJobsProvider provider,
        Action<TOptions, IServiceProvider> configure,
        string? sectionPath = null
    )
    {
        _provider = provider;
        _configureWithServices = configure;
        _sectionPath = sectionPath;
    }

    /// <summary>Claims the host's one durable-store slot, which also opts the node into coordinated membership.</summary>
    public void Register(JobsOptionsBuilder builder)
    {
        builder.RegisterDurableStorageProvider(_provider.ProviderName, AddServices);
    }

    public void AddServices(IServiceCollection services)
    {
        if (_configuration is not null)
        {
            _ConfigureFromSection(services, _configuration);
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

        // The schema itself is authored on the feature builder; the provider only attaches the validator that knows
        // its engine's identifier rules.
        services.AddOptions<JobsStorageOptions, TStorageValidator>();
        services.AddSingletonOptionValue<JobsStorageOptions>();

        var provider = _provider;

        provider.AddUnitOfWork(services);
        services.AddHeadlessGuidGenerator();
        services.TryAddSingleton(TimeProvider.System);

        services.TryAddSingleton(sp =>
        {
            var options = sp.GetRequiredService<IOptions<TOptions>>().Value;

            return RelationalJobsStorage.Create(
                provider,
                () => options.CreateConnection(provider.Dialect),
                options.CommandTimeoutSeconds,
                sp.GetRequiredService<IOptions<JobsStorageOptions>>().Value.Schema
            );
        });

        // The contribution factory reads options at first resolution, so a configured schema reaches the steps.
        services.AddHeadlessSchemaContribution(sp =>
            provider.SchemaContribution(
                sp.GetRequiredService<IOptions<TOptions>>().Value,
                sp.GetRequiredService<IOptions<JobsStorageOptions>>().Value
            )
        );

        services.AddSingleton<IJobPersistenceProvider>(static sp =>
        {
            var storage = sp.GetRequiredService<RelationalJobsStorage>();
            var guidGenerator = storage.Provider.GuidKind is { } kind
                ? sp.GetRequiredKeyedService<IGuidGenerator>(kind)
                : sp.GetRequiredService<IGuidGenerator>();

            return new RelationalJobPersistenceProvider(
                storage,
                sp.GetRequiredService<TimeProvider>(),
                guidGenerator,
                sp.GetRequiredService<IJobsOwnerIdentity>(),
                sp.GetRequiredService<SchedulerOptionsBuilder>(),
                sp.GetRequiredService<ILogger<RelationalJobPersistenceProvider>>(),
                sp.GetService<ICache>(),
                sp.GetService<JobsRunFilter>(),
                sp.GetService<JobsClusterConcurrency>(),
                sp.GetService<JobsMetrics>()
            );
        });

        services.AddStartupValidator<JobsClusterConcurrencyStartupValidator>();
        JobsStorageHealthCheck.Register(services, provider);
    }

    [UnconditionalSuppressMessage(
        "Trimming",
        "IL2026:RequiresUnreferencedCode",
        Justification = "The IConfiguration constructor that populates _configuration is annotated with RequiresUnreferencedCode."
    )]
    [UnconditionalSuppressMessage(
        "AOT",
        "IL3050:RequiresDynamicCode",
        Justification = "The IConfiguration constructor that populates _configuration is annotated with RequiresDynamicCode."
    )]
    private static void _ConfigureFromSection(IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<TOptions, TOptionsValidator>(configuration);
    }
}

/// <summary>What a provider package supplies to the shared store: its dialect, names, hooks, and capabilities.</summary>
internal sealed record RelationalJobsProvider(
    ISqlDialect Dialect,
    string ProviderName,
    string PackageName,
    string HealthCheckName,
    Func<IUnitOfWorkFactory, DbConnection, CancellationToken, ValueTask<IUnitOfWork>> BeginOwnedUnit,
    Action<IServiceCollection> AddUnitOfWork,
    Func<RelationalJobsOptions, JobsStorageOptions, SchemaContribution> SchemaContribution
)
{
    /// <summary>
    /// The sequential GUID layout the engine's clustered key wants, or <see langword="null" /> for the host's default
    /// generator.
    /// </summary>
    public SequentialGuidType? GuidKind { get; init; }

    /// <summary>Whether keyed jobs and idempotent enqueue are supported.</summary>
    public bool SupportsKeyedAndIdempotency { get; init; } = true;

    /// <summary>Whether workflow waits and signals are supported.</summary>
    public bool SupportsWorkflowSignals { get; init; } = true;

    /// <summary>Whether claims can honor a cluster-wide concurrency limit.</summary>
    public bool SupportsClusterConcurrency { get; init; } = true;
}
