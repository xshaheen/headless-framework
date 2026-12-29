// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using Headless.Caching;
using Headless.DistributedLocks;
using Headless.EntityFramework;
using Headless.Features;
using Headless.Hosting.Schema;
using Headless.Permissions;
using Headless.Settings;
using Headless.Sql;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;

namespace Tests;

[Collection<PostgreSqlSharedSchemaFixture>]
public sealed class PostgreSqlSinglePoolIntegrationTests(PostgreSqlSharedSchemaFixture fixture) : TestBase
{
    private const int _MaxPoolSize = 10;
    private const int _ConcurrentUnits = 20;

    [Fact]
    public async Task should_share_one_datasource_pool_across_pooled_ef_retries_and_raw_sql_enlistment()
    {
        var database = fixture.DerivedDatabaseName($"sp_{Guid.NewGuid():N}");
        await fixture.CreateDatabaseAsync(database, AbortToken);
        var baseConnectionString = fixture.ConnectionStringFor(database);
        var appName = $"headless_sp_{Guid.NewGuid():N}";

        try
        {
            var csb = new NpgsqlConnectionStringBuilder(baseConnectionString)
            {
                MaxPoolSize = _MaxPoolSize,
                PersistSecurityInfo = false,
                ApplicationName = appName,
            };
            await using var dataSource = NpgsqlDataSource.Create(csb.ConnectionString);

            var builder = Host.CreateApplicationBuilder();
            builder.Services.AddSingleton(TimeProvider.System);
            builder.Services.AddSingleton(Substitute.For<IDistributedLock>());
            builder.Services.AddHeadlessCaching(setup => setup.UseInMemory());
            builder.Services.AddPostgreSqlSql(dataSource);
            builder.Services.AddHeadlessSettings(setup => setup.UsePostgreSql());
            builder.Services.AddSettingDefinitionProvider<SinglePoolSettingDefinitionProvider>();
            builder.Services.AddHeadlessPermissions(setup => setup.UsePostgreSql());
            builder.Services.AddPermissionDefinitionProvider<SinglePoolPermissionDefinitionProvider>();
            builder.Services.AddHeadlessFeatures(setup => setup.UsePostgreSql());
            builder.Services.AddFeatureDefinitionProvider<SinglePoolFeatureDefinitionProvider>();
            builder.Services.AddHeadlessDbContextPool<SinglePoolDomainDbContext>(options =>
                options.UseNpgsql(dataSource, static npgsql =>
                    npgsql.EnableRetryOnFailure(
                        maxRetryCount: 3,
                        maxRetryDelay: TimeSpan.FromMilliseconds(50),
                        errorCodesToAdd: ["40001"]
                    )
                )
            );
            builder.Services.AddEntityFrameworkUnitOfWork();

            var maxObservedConnections = 0;

            using (var host = builder.Build())
            {
                await using (var initScope = host.Services.CreateAsyncScope())
                {
                    var db = initScope.ServiceProvider.GetRequiredService<SinglePoolDomainDbContext>();
                    await db.Database.EnsureCreatedAsync(AbortToken);
                    db.Model.GetEntityTypes().Select(e => e.ClrType).Should().Equal(typeof(SinglePoolDomainItem));

                    // Verify raw-SQL framework stores introduce zero EF Core migration diffs against a domain-only model.
                    await using var baselineDb = new SinglePoolDomainDbContext(
                        new DbContextOptionsBuilder<SinglePoolDomainDbContext>().UseNpgsql(dataSource).Options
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
                                    var attempt = Interlocked.Increment(ref attempts[index]);
                                    var efConnection = (NpgsqlConnection)db.Database.GetDbConnection();
                                    var resource = (IRelationalUnitOfWorkResource)unit.Resource!;
                                    var uowConnection = (NpgsqlConnection)resource.Connection;
                                    var uowTransaction = (NpgsqlTransaction)resource.Transaction;

                                    var efPid = await _BackendPidAsync(efConnection, uowTransaction, ct);
                                    var uowPid = await _BackendPidAsync(uowConnection, uowTransaction, ct);
                                    uowPid
                                        .Should()
                                        .Be(efPid, "EF and enlisted raw SQL must execute on the same backend");

                                    var activeConnections = await _CountAppConnectionsAsync(
                                        baseConnectionString,
                                        appName,
                                        ct
                                    );
                                    _RecordMax(ref maxObservedConnections, activeConnections);

                                    if (attempt == 1)
                                    {
                                        db.Items.Add(new SinglePoolDomainItem { Id = Guid.NewGuid(), Code = a1Code });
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

                                        await using var fault = new NpgsqlCommand(
                                            "DO $$ BEGIN RAISE EXCEPTION 'injected conflict' USING ERRCODE = 'serialization_failure'; END $$",
                                            uowConnection,
                                            uowTransaction
                                        );
                                        await fault.ExecuteNonQueryAsync(ct);
                                    }

                                    (await db.Items.AsNoTracking().AnyAsync(x => x.Code == a1Code, ct))
                                        .Should()
                                        .BeFalse("attempt 1 must have rolled back cleanly before attempt 2");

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
                                },
                                AbortToken
                            );
                        })
                );

                attempts.Should().OnlyContain(static count => count == 2);

                var finalConnections = await _CountAppConnectionsAsync(baseConnectionString, appName, AbortToken);
                _RecordMax(ref maxObservedConnections, finalConnections);
                maxObservedConnections
                    .Should()
                    .BeInRange(
                        1,
                        _MaxPoolSize,
                        "EF Core and all raw-SQL stores share one NpgsqlDataSource capped at Max Pool Size=10"
                    );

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

                await host.StopAsync(AbortToken);
            }

            // Disposing the host must not dispose the caller-owned NpgsqlDataSource.
            await using var afterHostDispose = await dataSource.OpenConnectionAsync(AbortToken);
            afterHostDispose.State.Should().Be(ConnectionState.Open);
        }
        finally
        {
            NpgsqlConnection.ClearAllPools();
            await using var admin = new NpgsqlConnection(fixture.AdminConnectionString);
            await admin.OpenAsync(AbortToken);
            await using var drop = new NpgsqlCommand($"""DROP DATABASE IF EXISTS "{database}" WITH (FORCE);""", admin);
            await drop.ExecuteNonQueryAsync(AbortToken);
        }
    }

    private static async Task<int> _BackendPidAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        CancellationToken cancellationToken
    )
    {
        await using var command = new NpgsqlCommand("SELECT pg_backend_pid();", connection, transaction);

        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
    }

    private static async Task<int> _CountAppConnectionsAsync(
        string adminProbeConnectionString,
        string appName,
        CancellationToken cancellationToken
    )
    {
        await using var connection = new NpgsqlConnection(adminProbeConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT COUNT(*) FROM pg_stat_activity WHERE datname = current_database() AND application_name = @appName;",
            connection
        );
        command.Parameters.AddWithValue("appName", appName);

        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
    }

    private static void _RecordMax(ref int target, int candidate)
    {
        int current;

        while (candidate > (current = Volatile.Read(ref target)))
        {
            if (Interlocked.CompareExchange(ref target, candidate, current) == current)
            {
                break;
            }
        }
    }
}
