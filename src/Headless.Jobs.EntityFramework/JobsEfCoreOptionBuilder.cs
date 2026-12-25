// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Jobs.Infrastructure;
using Headless.Sql;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Headless.Jobs;

/// <summary>
/// Fluent builder for configuring the Entity Framework Core operational store registered by
/// <c>UseEntityFramework</c>. Allows selecting the DbContext strategy and connection pool size.
/// The schema every Jobs table is mapped into is owned by the feature, not by this provider —
/// configure it with <c>JobsOptionsBuilder.ConfigureStorage</c>.
/// </summary>
/// <typeparam name="TTimeJob">The concrete time job entity type for this application.</typeparam>
/// <typeparam name="TCronJob">The concrete cron job entity type for this application.</typeparam>
public sealed class JobsEfCoreOptionBuilder<TTimeJob, TCronJob>
    where TTimeJob : TimeJobEntity<TTimeJob>, new()
    where TCronJob : CronJobEntity, new()
{
    internal Action<IServiceCollection> ConfigureServices { get; set; } = _ => { };
    internal Type? ClaimStrategyTypeDefinition { get; private set; }

    // The installed backend's GUID ordering, declared once by the provider package that supplies the native claim
    // strategy. Every row the EF store writes — occurrences materialized by the shared provider included — is keyed
    // with the same generator the native strategy uses, so SQL Server clustered-key locality is not lost on the paths
    // that do not go through the native strategy. Null on generic EF (no backend package installed): unkeyed default.
    internal SequentialGuidType? GuidGeneratorKey { get; private set; }
    internal int PoolSize { get; set; } = 1024;

    internal JobsSqlDialect? Dialect { get; private set; }

    /// <summary>
    /// Uses optimistic compare-and-swap claims with the database dialect that renders the store's lease SQL.
    /// </summary>
    /// <param name="dialect">The PostgreSQL, SQL Server, or SQLite dialect matching the Jobs context.</param>
    /// <exception cref="ArgumentNullException"><paramref name="dialect"/> is null.</exception>
    /// <exception cref="InvalidOperationException">A claim strategy has already been selected.</exception>
    public JobsEfCoreOptionBuilder<TTimeJob, TCronJob> UsePortableClaims(ISqlDialect dialect)
    {
        _SetDialect(dialect);
        return this;
    }

    private void _SetDialect(ISqlDialect dialect)
    {
        if (Dialect is not null)
        {
            throw new InvalidOperationException(
                "A Jobs EF claim strategy is already configured. Select exactly one database claim strategy."
            );
        }

        Dialect = new JobsSqlDialect(dialect);
    }

    internal void UseClaimStrategy(
        Type openGenericStrategyType,
        SequentialGuidType guidGeneratorKey,
        ISqlDialect dialect
    )
    {
        Argument.IsNotNull(openGenericStrategyType);

        if (
            !openGenericStrategyType.IsGenericTypeDefinition
            || openGenericStrategyType.GetGenericArguments().Length != 3
        )
        {
            throw new ArgumentException(
                "A Jobs EF claim strategy must be an open generic type with DbContext, time-job, and cron-job parameters.",
                nameof(openGenericStrategyType)
            );
        }

        _SetDialect(dialect);
        ClaimStrategyTypeDefinition = openGenericStrategyType;
        GuidGeneratorKey = guidGeneratorKey;
    }

    /// <summary>
    /// Uses the application's existing <typeparamref name="TDbContext"/> to store job data alongside
    /// other application tables. The job entities must be configured in the existing context.
    /// </summary>
    /// <remarks>
    /// Jobs creates the context outside any request scope, from its pooled factory and cloned onto a unit of work's
    /// connection for coordinated writes, so it must declare a public constructor accepting a single
    /// <c>DbContextOptions&lt;TDbContext&gt;</c> argument. A <c>HeadlessDbContext</c> qualifies: a context created
    /// outside a scope opens its own scope for the save pipeline.
    /// </remarks>
    /// <exception cref="InvalidOperationException">
    /// <typeparamref name="TDbContext"/> has no constructor accepting only <c>DbContextOptions&lt;TDbContext&gt;</c>.
    /// </exception>
    /// <typeparam name="TDbContext">The application <see cref="DbContext"/> that includes the job entities.</typeparam>
    /// <param name="configurationType">Controls how the EF model is registered (pooled or non-pooled).</param>
    public JobsEfCoreOptionBuilder<TTimeJob, TCronJob> UseApplicationDbContext<TDbContext>(
        ConfigurationType configurationType
    )
        where TDbContext : DbContext
    {
        // Fail at the registration call rather than later, when the service collection is configured.
        CoordinatedWriteContextFactory.RequireOptionsConstructor<TDbContext>();
        ServiceBuilder.UseApplicationDbContext<TDbContext, TTimeJob, TCronJob>(this, configurationType);
        return this;
    }

    /// <summary>
    /// Uses a dedicated <typeparamref name="TDbContext"/> that derives from
    /// <c>JobsDbContext&lt;TTimeJob, TCronJob&gt;</c> to isolate job storage from the application
    /// database.
    /// </summary>
    /// <typeparam name="TDbContext">A <c>JobsDbContext</c>-derived context for job-only storage.</typeparam>
    /// <param name="optionsAction">Callback to configure the EF Core <see cref="DbContextOptionsBuilder"/>
    /// (e.g., connection string, provider).</param>
    public JobsEfCoreOptionBuilder<TTimeJob, TCronJob> UseJobsDbContext<TDbContext>(
        Action<DbContextOptionsBuilder> optionsAction
    )
        where TDbContext : JobsDbContext<TTimeJob, TCronJob>
    {
        ServiceBuilder.UseJobsDbContext<TDbContext, TTimeJob, TCronJob>(this, optionsAction);
        return this;
    }

    /// <summary>Sets the EF Core DbContext pool size. Must be greater than zero. Default is 1024.</summary>
    /// <param name="poolSize">The maximum number of pooled DbContext instances.</param>
    public JobsEfCoreOptionBuilder<TTimeJob, TCronJob> SetDbContextPoolSize(int poolSize)
    {
        PoolSize = poolSize;
        return this;
    }
}
