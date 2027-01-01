// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.AuditLog.PostgreSql.EntityFramework;
using Headless.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Headless.AuditLog;

/// <summary>Configures Entity Framework audit log storage on PostgreSQL.</summary>
public static class SetupAuditLogPostgreSqlEntityFramework
{
    /// <summary>
    /// The <see cref="ISeeder.Name" /> of the seeder that creates the missing months of a partitioned audit log in the
    /// <c>seed</c> step. A seeder that writes audited rows selects it in <see cref="ISeeder.DependsOn" />.
    /// </summary>
    /// <example>
    /// <code>
    /// public IEnumerable&lt;ISeeder&gt; DependsOn(IReadOnlyList&lt;ISeeder&gt; seeders) =>
    ///     seeders.Where(s => s.Name == SetupAuditLogPostgreSqlEntityFramework.PartitionsSeederName);
    /// </code>
    /// </example>
    public const string PartitionsSeederName = "AuditLogPartitions";

    extension(HeadlessAuditLogSetupBuilder setup)
    {
        /// <summary>
        /// Configures the audit log to persist entries through <typeparamref name="TContext"/>, an EF Core context on
        /// PostgreSQL. It registers everything <c>UseEntityFramework&lt;TContext&gt;()</c> does, with a retention purge
        /// that passes the append-only trigger (or runs through the owner's function, with
        /// <see cref="AuditLogPurgeAuthority.Owner"/>), and <see cref="IAuditLogPartitions{TContext}"/> for a table
        /// partitioned by month. Every retention run and the <c>seed</c> step create the missing months of such a table;
        /// see <see cref="PartitionsSeederName"/>.
        /// </summary>
        /// <typeparam name="TContext">
        /// The <c>DbContext</c> subclass that owns the audit log table. The context must call
        /// <c>modelBuilder.ConfigureHeadlessAuditLog(this)</c> inside <c>OnModelCreating</c>.
        /// </typeparam>
        /// <returns>The setup builder for chaining.</returns>
        /// <remarks>
        /// The application's migrations own the table: make it append-only or partitioned with
        /// <c>migrationBuilder.AddHeadlessPostgreSqlAuditLogAppendOnly(...)</c> and
        /// <c>migrationBuilder.AddHeadlessPostgreSqlAuditLogPartitions(...)</c>. A startup gate refuses a context that
        /// runs on another database.
        /// </remarks>
        public HeadlessAuditLogSetupBuilder UsePostgreSqlEntityFramework<TContext>()
            where TContext : DbContext
        {
            setup.RegisterExtension(
                new SetupAuditLogEntityFramework.EntityFrameworkAuditLogOptionsExtension(
                    typeof(TContext),
                    StorageProvider.PostgreSql,
                    static (services, _) => _AddPostgreSqlServices<TContext>(services)
                )
            );

            return setup;
        }
    }

    private static void _AddPostgreSqlServices<TContext>(IServiceCollection services)
        where TContext : DbContext
    {
        services.TryAddSingleton<IAuditLogRetention<TContext>, PostgreSqlEfAuditLogRetention<TContext>>();
        services.TryAddSingleton<IAuditLogPartitions<TContext>, PostgreSqlEfAuditLogPartitions<TContext>>();
        services.TryAddSingleton<PostgreSqlEfAuditLogPartitionCatalog<TContext>>();
        services.TryAddSingleton<IAuditLogPartitionsExecutor, PostgreSqlEfAuditLogPartitionsExecutor<TContext>>();
        services.AddRetentionTarget<AuditLogPartitionsRetentionTarget>();
        services.AddSeeder<PostgreSqlEfAuditLogPartitionsSeeder<TContext>>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IInterceptor, PostgreSqlAuditWriteFailureInterceptor>());
    }
}
