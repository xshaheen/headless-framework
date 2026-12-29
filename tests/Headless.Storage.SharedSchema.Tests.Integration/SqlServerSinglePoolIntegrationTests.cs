// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using Headless;
using Headless.Caching;
using Headless.Coordination;
using Headless.DistributedLocks;
using Headless.EntityFramework;
using Headless.Features;
using Headless.Hosting;
using Headless.Hosting.Schema;
using Headless.Jobs;
using Headless.Permissions;
using Headless.Settings;
using Headless.Sql;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Tests;

[Collection<SqlServerSharedSchemaFixture>]
public sealed class SqlServerSinglePoolIntegrationTests(SqlServerSharedSchemaFixture fixture) : TestBase
{
    private const int _ConcurrentUnits = 10;
    private const int _InjectedTransientErrorNumber = 50001;
    private const int _MaxRetryCount = 15;

    [Fact]
    public async Task should_commit_pooled_ef_and_raw_sql_enlistment_atomically_across_retries_with_zero_leaked_transactions()
    {
        var database = fixture.DerivedDatabaseName($"sp_{Guid.NewGuid():N}");
        await fixture.CreateDatabaseAsync(database, AbortToken);
        var connectionString = fixture.ConnectionStringFor(database);

        try
        {
            var builder = Host.CreateApplicationBuilder();
            builder.Services.AddSingleton(TimeProvider.System);
            builder.Services.AddSingleton(Substitute.For<IDistributedLock>());
            builder.Services.AddHeadlessCaching(setup => setup.UseInMemory());
            builder.Services.AddSqlServerSql(connectionString);
            builder.Services.AddHeadlessSettings(setup => setup.UseSqlServer());
            builder.Services.AddSettingDefinitionProvider<SinglePoolSettingDefinitionProvider>();
            builder.Services.AddHeadlessPermissions(setup => setup.UseSqlServer());
            builder.Services.AddPermissionDefinitionProvider<SinglePoolPermissionDefinitionProvider>();
            builder.Services.AddHeadlessFeatures(setup => setup.UseSqlServer());
            builder.Services.AddFeatureDefinitionProvider<SinglePoolFeatureDefinitionProvider>();
            builder.Services.AddHeadlessCoordination(setup => setup.UseSqlServer());
            builder.Services.AddModule<SinglePoolJobsModule>();
            builder.Services.AddHeadlessJobs(setup =>
            {
                // No scheduler claims a run, so the committed and rolled-back rows stay as the units left them.
                setup.DisableBackgroundServices();
                setup.UseSqlServer();
            });
            builder.Services.AddHeadlessDbContextPool<SinglePoolDomainDbContext>(options =>
                options.UseSqlServer(connectionString, static sql =>
                    // Headroom for SQL Server 1205 key-range deadlocks during concurrent first-time scope inserts
                    // alongside the injected 50001 fault.
                    sql.EnableRetryOnFailure(
                        maxRetryCount: _MaxRetryCount,
                        maxRetryDelay: TimeSpan.FromMilliseconds(50),
                        errorNumbersToAdd: [_InjectedTransientErrorNumber]
                    )
                )
            );
            builder.Services.AddEntityFrameworkUnitOfWork();

            using (var host = builder.Build())
            {
                await using (var initScope = host.Services.CreateAsyncScope())
                {
                    var db = initScope.ServiceProvider.GetRequiredService<SinglePoolDomainDbContext>();
                    await db.Database.EnsureCreatedAsync(AbortToken);
                    db.Model.GetEntityTypes().Select(e => e.ClrType).Should().Equal(typeof(SinglePoolDomainItem));

                    await using var baselineDb = new SinglePoolDomainDbContext(
                        new DbContextOptionsBuilder<SinglePoolDomainDbContext>().UseSqlServer(connectionString).Options
                    );
                    var differ = db.GetService<IMigrationsModelDiffer>();
                    var differences = differ.GetDifferences(
                        baselineDb.GetService<IDesignTimeModel>().Model.GetRelationalModel(),
                        db.GetService<IDesignTimeModel>().Model.GetRelationalModel()
                    );
                    differences.Should().BeEmpty();
                }

                await host.Services.GetRequiredService<SchemaRunner>().ApplyAsync(AbortToken);

                await host.StartAsync(AbortToken);

                var factory = host.Services.GetRequiredService<IUnitOfWorkFactory>();
                var attempts = new int[_ConcurrentUnits];
                var faultInjected = new int[_ConcurrentUnits];
                var deadlockRetries = new int[_ConcurrentUnits];
                var committedJobs = new SinglePoolJobRun[_ConcurrentUnits];
                var scheduledJobIds = new ConcurrentBag<Guid>();

                await Task.WhenAll(
                    Enumerable
                        .Range(0, _ConcurrentUnits)
                        .Select(async index =>
                        {
                            var tenantId = $"tenant-{index}";
                            var a1Code = $"item-{index}-a1";
                            var a2Code = $"item-{index}-a2";
                            var a1Role = $"role-a1-{index}";
                            var a2Role = $"role-a2-{index}";

                            await using var scope = host.Services.CreateAsyncScope();
                            var db = scope.ServiceProvider.GetRequiredService<SinglePoolDomainDbContext>();

                            await factory.RunAsync(
                                db,
                                async (unit, ct) =>
                                {
                                    Interlocked.Increment(ref attempts[index]);

                                    try
                                    {
                                        var efConnection = (SqlConnection)db.Database.GetDbConnection();
                                        var resource = (IRelationalUnitOfWorkResource)unit.Resource!;
                                        var uowConnection = (SqlConnection)resource.Connection;
                                        var uowTransaction = (SqlTransaction)resource.Transaction;

                                        var efSpid = await _SessionIdAsync(efConnection, uowTransaction, ct);
                                        var uowSpid = await _SessionIdAsync(uowConnection, uowTransaction, ct);
                                        uowSpid
                                            .Should()
                                            .Be(efSpid, "EF and enlisted raw SQL must share one SQL Server session");

                                        if (Volatile.Read(ref faultInjected[index]) == 0)
                                        {
                                            db.Items.Add(
                                                new SinglePoolDomainItem { Id = Guid.NewGuid(), Code = a1Code }
                                            );
                                            await db.SaveChangesAsync(ct);
                                            await unit.Settings.SetForTenantAsync(
                                                SinglePoolSettingDefinitionProvider.MarkerSetting,
                                                $"v1-{index}",
                                                tenantId,
                                                cancellationToken: ct
                                            );
                                            await unit.Permissions.GrantToRoleAsync(
                                                SinglePoolPermissionDefinitionProvider.MarkerPermission,
                                                a1Role,
                                                ct
                                            );
                                            await unit.Features.SetForTenantAsync(
                                                SinglePoolFeatureDefinitionProvider.MarkerFeature,
                                                $"f1-{index}",
                                                tenantId,
                                                cancellationToken: ct
                                            );
                                            await scheduleJobsAsync();

                                            await using var fault = new SqlCommand(
                                                $"THROW {_InjectedTransientErrorNumber}, 'injected transient retry', 1;",
                                                uowConnection,
                                                uowTransaction
                                            );

                                            try
                                            {
                                                await fault.ExecuteNonQueryAsync(ct);
                                            }
                                            catch (SqlException ex) when (ex.Number == _InjectedTransientErrorNumber)
                                            {
                                                Interlocked.Increment(ref faultInjected[index]);
                                                throw;
                                            }
                                        }

                                        (await db.Items.AsNoTracking().AnyAsync(x => x.Code == a1Code, ct))
                                            .Should()
                                            .BeFalse(
                                                "the fault-injected attempt must have rolled back cleanly before retrying"
                                            );

                                        db.Items.Add(new SinglePoolDomainItem { Id = Guid.NewGuid(), Code = a2Code });
                                        await db.SaveChangesAsync(ct);
                                        await unit.Settings.SetForTenantAsync(
                                            SinglePoolSettingDefinitionProvider.MarkerSetting,
                                            $"v2-{index}",
                                            tenantId,
                                            cancellationToken: ct
                                        );
                                        await unit.Permissions.GrantToRoleAsync(
                                            SinglePoolPermissionDefinitionProvider.MarkerPermission,
                                            a2Role,
                                            ct
                                        );
                                        await unit.Features.SetForTenantAsync(
                                            SinglePoolFeatureDefinitionProvider.MarkerFeature,
                                            $"f2-{index}",
                                            tenantId,
                                            cancellationToken: ct
                                        );
                                        await scheduleJobsAsync();
                                    }
                                    catch (Exception ex) when (_IsDeadlockVictim(ex))
                                    {
                                        Interlocked.Increment(ref deadlockRetries[index]);
                                        throw;
                                    }

                                    // Each call overwrites the last, so the committing attempt's jobs remain.
                                    async Task scheduleJobsAsync()
                                    {
                                        var run = await SinglePoolJobs.ScheduleAsync(unit, index, ct);
                                        committedJobs[index] = run;

                                        foreach (var id in run.Ids)
                                        {
                                            scheduledJobIds.Add(id);
                                        }
                                    }
                                },
                                AbortToken
                            );
                        })
                );

                // Concurrent first-time scope inserts on SQL Server can trigger transient 1205 deadlock retries in
                // addition to the injected 50001 fault; any other retry cause still fails the exact attempt count.
                for (var i = 0; i < _ConcurrentUnits; i++)
                {
                    faultInjected[i].Should().Be(1);
                    attempts[i]
                        .Should()
                        .Be(
                            2 + deadlockRetries[i],
                            "unit {0} should only retry for the injected fault and SQL Server 1205 deadlocks",
                            i
                        );
                }

                await using (var verifyScope = host.Services.CreateAsyncScope())
                {
                    var db = verifyScope.ServiceProvider.GetRequiredService<SinglePoolDomainDbContext>();
                    var codes = await db.Items.AsNoTracking().Select(x => x.Code).ToListAsync(AbortToken);
                    codes.Should().HaveCount(_ConcurrentUnits);
                    codes.Should().OnlyContain(static c => c.EndsWith("-a2", StringComparison.Ordinal));

                    var settingManager = verifyScope.ServiceProvider.GetRequiredService<ISettingManager>();
                    var grantStore = verifyScope.ServiceProvider.GetRequiredService<IPermissionGrantStore>();
                    var featureManager = verifyScope.ServiceProvider.GetRequiredService<IFeatureManager>();

                    for (var i = 0; i < _ConcurrentUnits; i++)
                    {
                        var setting = await settingManager.GetValueAsync(
                            SinglePoolSettingDefinitionProvider.MarkerSetting,
                            SettingValueProviderNames.Tenant,
                            $"tenant-{i}",
                            fallback: false,
                            AbortToken
                        );
                        setting.Value.Should().Be($"v2-{i}");

                        var feature = await featureManager.GetValueAsync(
                            SinglePoolFeatureDefinitionProvider.MarkerFeature,
                            FeatureValueProviderNames.Tenant,
                            $"tenant-{i}",
                            fallback: false,
                            AbortToken
                        );
                        feature.Value.Should().Be($"f2-{i}");

                        (
                            await grantStore.IsGrantedAsync(
                                SinglePoolPermissionDefinitionProvider.MarkerPermission.Name,
                                PermissionGrantProviderNames.Role,
                                $"role-a1-{i}",
                                AbortToken
                            )
                        )
                            .Should()
                            .Be(PermissionGrantStatus.Undefined);

                        (
                            await grantStore.IsGrantedAsync(
                                SinglePoolPermissionDefinitionProvider.MarkerPermission.Name,
                                PermissionGrantProviderNames.Role,
                                $"role-a2-{i}",
                                AbortToken
                            )
                        )
                            .Should()
                            .Be(PermissionGrantStatus.Granted);
                    }
                }

                await SinglePoolJobs.AssertOnlyCommittedAsync(
                    host.Services.GetRequiredService<IJobInspector>(),
                    committedJobs,
                    scheduledJobIds,
                    AbortToken
                );

                await host.StopAsync(AbortToken);
            }

            // Confirm zero leaked active transactions remain in this database after pooled contexts are returned.
            await using var probe = new SqlConnection(connectionString);
            await probe.OpenAsync(AbortToken);
            await using var txCount = new SqlCommand(
                """
                SELECT COUNT(*)
                FROM sys.dm_tran_session_transactions st
                JOIN sys.dm_exec_sessions s ON s.session_id = st.session_id
                WHERE s.database_id = DB_ID()
                  AND st.session_id <> @@SPID;
                """,
                probe
            );
            var openTransactions = Convert.ToInt32(
                await txCount.ExecuteScalarAsync(AbortToken),
                CultureInfo.InvariantCulture
            );
            openTransactions.Should().Be(0);
        }
        finally
        {
            SqlConnection.ClearAllPools();
            await using var admin = new SqlConnection(fixture.AdminConnectionString);
            await admin.OpenAsync(AbortToken);
            await using var drop = new SqlCommand(
                $"""
                IF DB_ID(N'{database}') IS NOT NULL
                BEGIN
                    ALTER DATABASE [{database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE;
                    DROP DATABASE [{database}];
                END;
                """,
                admin
            );
            await drop.ExecuteNonQueryAsync(AbortToken);
        }
    }

    private static async Task<int> _SessionIdAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        CancellationToken cancellationToken
    )
    {
        await using var command = new SqlCommand("SELECT @@SPID;", connection, transaction);

        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
    }

    private static bool _IsDeadlockVictim(Exception exception) =>
        RelationalFaults.FindDatabaseException(exception) is { } dbException
        && RelationalFaults.GetSqlServerErrorNumbers(dbException).Contains(SqlErrorCodes.SqlServer.DeadlockVictim);
}
