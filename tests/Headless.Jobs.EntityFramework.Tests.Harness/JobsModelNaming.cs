// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Hosting;
using Headless.Jobs;
using Headless.Sql;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>
/// Builds the Jobs model a consumer-hosted context gets from the Jobs model customizer for one EF provider, without a
/// database, so the storage names it produces can be asserted per provider.
/// </summary>
public static class JobsModelNaming
{
    /// <summary>Builds the design-time model, which keeps the check constraints the runtime model drops.</summary>
    /// <param name="dialect">The dialect matching the EF provider.</param>
    /// <param name="useProvider">Selects the EF provider the model targets.</param>
    /// <param name="consumerMappings">
    /// Mappings the consumer's <c>OnModelCreating</c> applies after the Jobs configurations, such as a renamed column.
    /// </param>
    public static IModel BuildDesignTimeModel(
        ISqlDialect dialect,
        Action<DbContextOptionsBuilder> useProvider,
        Action<ModelBuilder>? consumerMappings = null
    )
    {
        var services = new ServiceCollection();
        services.AddSingleton(new JobsSqlDialect(dialect));
        services.AddSingleton(new JobsStorageOptions { Schema = HeadlessStorageDefaults.Schema });
        var provider = services.BuildServiceProvider();

        var builder = new DbContextOptionsBuilder<NamingProbeDbContext>();
        useProvider(builder);
        builder
            .ReplaceService<IModelCustomizer, JobsModelCustomizer<TimeJobEntity, CronJobEntity>>()
            .UseApplicationServiceProvider(provider)
            // EF caches the model per context type; a private internal provider keeps each provider's model apart.
            .EnableServiceProviderCaching(false);

        using var context = new NamingProbeDbContext(builder.Options, consumerMappings);

        return context.GetService<IDesignTimeModel>().Model;
    }

    /// <summary>The names of every index on <paramref name="entity" />.</summary>
    public static IEnumerable<string?> IndexNames(this IEntityType entity) =>
        entity.GetIndexes().Select(index => index.GetDatabaseName());

    /// <summary>The column <paramref name="property" /> maps to in the entity's own table.</summary>
    public static string? ColumnName(this IEntityType entity, string property) =>
        entity
            .FindProperty(property)!
            .GetColumnName(StoreObjectIdentifier.Table(entity.GetTableName()!, entity.GetSchema()));

    /// <summary>
    /// The column the lease member <paramref name="property" /> maps to in the entity's own table. The lease is a
    /// complex property, so its members are not properties of the entity itself.
    /// </summary>
    public static string? LeaseColumnName(this IEntityType entity, string property) =>
        entity
            .FindComplexProperty(nameof(TimeJobEntity.Lease))!
            .ComplexType.FindProperty(property)!
            .GetColumnName(StoreObjectIdentifier.Table(entity.GetTableName()!, entity.GetSchema()));

    private sealed class NamingProbeDbContext(
        DbContextOptions<NamingProbeDbContext> options,
        Action<ModelBuilder>? consumerMappings
    ) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            consumerMappings?.Invoke(modelBuilder);
        }
    }
}
