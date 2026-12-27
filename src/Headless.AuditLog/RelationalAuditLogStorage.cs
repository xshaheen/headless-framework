// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;
using Headless.Context;
using Headless.Hosting;
using Headless.Hosting.Schema;
using Headless.MultiTenancy;
using Headless.Sql;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Headless.AuditLog;

/// <summary>Registers the relational audit log, its store and reader, and a provider's schema contribution.</summary>
internal static class RelationalAuditLogStorage
{
    public static void AddServices<TOptions>(
        IServiceCollection services,
        ISqlDialect dialect,
        RelationalAuditLogProvider provider,
        Func<TOptions, RelationalAuditLogTable, AuditLogStorageOptions, SchemaContribution> createContribution
    )
        where TOptions : RelationalAuditLogOptions
    {
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IValidator<AuditLogStorageOptions>>(
                new RelationalAuditLogStorageOptionsValidator(
                    provider.Provider,
                    provider.JsonColumnTypes,
                    provider.JsonColumnTypeMessage
                )
            )
        );
        services.AddOptions<AuditLogStorageOptions>().ValidateFluentValidation().ValidateOnStart();
        services.TryAddSingleton(sp =>
        {
            var storageOptions = sp.GetRequiredService<IOptions<AuditLogStorageOptions>>().Value;

            return new RelationalAuditLogTable(
                dialect,
                sp.GetRequiredService<IOptions<TOptions>>().Value,
                storageOptions,
                provider.DefaultJsonColumnType,
                provider.CreateCreatedAtBinder?.Invoke(storageOptions)
            );
        });

        // The contribution factory reads options at first resolution, so configured names reach the steps.
        services.AddHeadlessSchemaContribution(sp =>
            createContribution(
                sp.GetRequiredService<IOptions<TOptions>>().Value,
                sp.GetRequiredService<RelationalAuditLogTable>(),
                sp.GetRequiredService<IOptions<AuditLogStorageOptions>>().Value
            )
        );

        var storageTag = provider.Provider switch
        {
            StorageProvider.PostgreSql => AuditLogMetrics.StoragePostgreSql,
            StorageProvider.SqlServer => AuditLogMetrics.StorageSqlServer,
            _ => throw new ArgumentOutOfRangeException(
                nameof(provider),
                provider.Provider,
                "Unknown storage provider."
            ),
        };

        services.TryAddSingleton(new RelationalAuditLogStorageKind(storageTag));
        services.TryAddSingleton(sp => new RelationalAuditLogWriter(
            sp.GetRequiredService<RelationalAuditLogTable>(),
            sp.GetRequiredService<AuditLogMetrics>(),
            storageTag
        ));
        services.TryAddSingleton<RelationalAuditLogEnlistment>();
        services.AddStartupValidator<RelationalAuditLogEnlistmentStartupValidator>();
        services.TryAddScoped<IAuditLogStore, RelationalAuditLogStore>();
        // Scoped like the EF storage's, so an entry joins the transaction of the scope's TContext.
        services.TryAddScoped(typeof(IAuditLog<>), typeof(RelationalAuditLog<>));
        services.TryAddSingleton(typeof(IAuditLogWriter<>), typeof(RelationalStandaloneAuditLog<>));
        services.TryAddSingleton(typeof(IReadAuditLog<>), typeof(RelationalReadAuditLog<>));
        services.TryAddSingleton(sp =>
            provider.CreatePurgeStatements(
                sp.GetRequiredService<RelationalAuditLogTable>(),
                sp.GetRequiredService<IOptions<AuditLogStorageOptions>>().Value
            )
        );
        services.TryAddSingleton(typeof(IAuditLogRetention<>), typeof(RelationalAuditLogRetention<>));
        services.TryAddSingleton<IAuditLogRetentionExecutor>(sp => new AuditLogRetentionExecutor<object>(
            sp.GetRequiredService<IAuditLogRetention<object>>()
        ));
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<ICurrentTenant, NullCurrentTenant>();
        services.TryAddSingleton<ICurrentUser, NullCurrentUser>();
        services.TryAddSingleton<ICorrelationIdProvider, ActivityCorrelationIdProvider>();
    }
}

/// <summary>How one relational provider stores the audit log, beyond what its dialect already says.</summary>
/// <param name="Provider">The database whose identifier rules the storage options must satisfy.</param>
/// <param name="DefaultJsonColumnType">The JSON column type used when none is configured.</param>
/// <param name="JsonColumnTypes">The JSON column types the provider accepts.</param>
/// <param name="JsonColumnTypeMessage">The validation message for any other JSON column type.</param>
/// <param name="CreatePurgeStatements">Builds the retention purge for the table and its purge authority.</param>
/// <param name="CreateCreatedAtBinder">
/// Builds the <c>CreatedAt</c> binder for the configured column type, or <see langword="null"/> to bind every instant as
/// the dialect's timestamp.
/// </param>
internal sealed record RelationalAuditLogProvider(
    StorageProvider Provider,
    AuditLogJsonColumnType DefaultJsonColumnType,
    IReadOnlyCollection<AuditLogJsonColumnType> JsonColumnTypes,
    string JsonColumnTypeMessage,
    Func<RelationalAuditLogTable, AuditLogStorageOptions, AuditLogPurgeStatements> CreatePurgeStatements,
    Func<AuditLogStorageOptions, AuditLogCreatedAtBinder>? CreateCreatedAtBinder = null
);
