// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Data;
using System.Text.RegularExpressions;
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
using Headless.Testing;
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
public sealed partial class PostgreSqlSinglePoolIntegrationTests(PostgreSqlSharedSchemaFixture fixture) : TestBase
{
    private const int _MaxPoolSize = 10;
    private const int _ConcurrentUnits = 20;
    private const string _ProbeSavepointPrefix = "observer_probe_";

    [Fact]
    public async Task should_share_one_datasource_pool_across_pooled_ef_retries_and_raw_sql_enlistment()
    {
        var database = fixture.DerivedDatabaseName($"sp_{Guid.NewGuid():N}");
        await fixture.CreateDatabaseAsync(database, AbortToken);
        var baseConnectionString = fixture.ConnectionStringFor(database);
        var appName = $"headless_sp_{Guid.NewGuid():N}";

        try
        {
            // The server's own statement log is the observer: Npgsql sends a savepoint in front of the next command,
            // so no client-side activity or command log reports it. Set before the pool opens its first session.
            await _ExecuteAdminAsync($"""ALTER DATABASE "{database}" SET log_statement = 'all';""");

            var csb = new NpgsqlConnectionStringBuilder(baseConnectionString)
            {
                MaxPoolSize = _MaxPoolSize,
                PersistSecurityInfo = false,
                ApplicationName = appName,
            };
            await using var dataSource = NpgsqlDataSource.Create(csb.ConnectionString);

            // The server container outlives a test run, so its log also holds earlier runs: read from here on.
            var logStart = await _LogMarkerAsync(dataSource);
            var probeSavepoint = $"{_ProbeSavepointPrefix}{Guid.NewGuid():N}";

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
            builder.Services.AddHeadlessCoordination(setup => setup.UsePostgreSql());
            builder.Services.AddModule<SinglePoolJobsModule>();
            builder.Services.AddHeadlessJobs(setup =>
            {
                // No scheduler claims a run, so the committed and rolled-back rows stay as the units left them.
                setup.DisableBackgroundServices();
                setup.UsePostgreSql();
            });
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

                // A savepoint of the test's own, so that an observer that saw none would fail instead of passing.
                await using (var probe = await dataSource.OpenConnectionAsync(AbortToken))
                {
                    await using var probeTransaction = await probe.BeginTransactionAsync(AbortToken);
                    await probeTransaction.SaveAsync(probeSavepoint, AbortToken);
                    await using var select = new NpgsqlCommand("SELECT 1;", probe, probeTransaction);
                    await select.ExecuteScalarAsync(AbortToken);
                    await probeTransaction.RollbackAsync(AbortToken);
                }

                var factory = host.Services.GetRequiredService<IUnitOfWorkFactory>();
                var attempts = new int[_ConcurrentUnits];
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

                            // EF Core puts its own savepoint around a save inside a transaction; with it off, any
                            // savepoint the log holds comes from a framework store.
                            db.Database.AutoSavepointsEnabled = false;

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
                                        await scheduleJobsAsync();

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
                                    await scheduleJobsAsync();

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

                await SinglePoolJobs.AssertOnlyCommittedAsync(
                    host.Services.GetRequiredService<IJobInspector>(),
                    committedJobs,
                    scheduledJobIds,
                    AbortToken
                );

                await host.StopAsync(AbortToken);
            }

            var statements = await _ReadStatementLogAsync(dataSource, logStart);
            statements.Should().Contain(s => s.Contains("time_jobs", StringComparison.Ordinal));
            var savepoints = statements
                .Where(s => s.Contains("SAVEPOINT", StringComparison.OrdinalIgnoreCase))
                .ToList();
            savepoints.Should().Contain(s => s.Contains(probeSavepoint), "the log records the savepoints sent");

            // Matched by prefix: the same test running from another checkout shares the server and sets its own probe.
            savepoints
                .Should()
                .OnlyContain(s => s.Contains(_ProbeSavepointPrefix), "only a probe may set a savepoint");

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

    /// <summary>Sends a statement that marks a position in the server's statement log, and returns its mark.</summary>
    private async Task<string> _LogMarkerAsync(NpgsqlDataSource dataSource)
    {
        var marker = $"log-marker-{Guid.NewGuid():N}";
        await using var command = dataSource.CreateCommand($"SELECT '{marker}';");
        await command.ExecuteScalarAsync(AbortToken);

        return marker;
    }

    /// <summary>
    /// The statements PostgreSQL logged after <paramref name="startMarker" /> and before this call, for the databases
    /// that log statements.
    /// </summary>
    private async Task<IReadOnlyList<string>> _ReadStatementLogAsync(NpgsqlDataSource dataSource, string startMarker)
    {
        var endMarker = await _LogMarkerAsync(dataSource);

        var log = await Eventually.UntilAsync(
            async ct => (await fixture.Container.GetLogsAsync(timestampsEnabled: false, ct: ct)).Stderr,
            text => text.Contains(endMarker, StringComparison.Ordinal),
            timeout: TimeSpan.FromSeconds(30),
            interval: TimeSpan.FromMilliseconds(100),
            cancellationToken: AbortToken
        );

        // A statement's later lines start with a tab.
        return LogEntrySeparatorRegex
            .Split(log)
            .SkipWhile(entry => !entry.Contains(startMarker, StringComparison.Ordinal))
            .Skip(1)
            .TakeWhile(entry => !entry.Contains(endMarker, StringComparison.Ordinal))
            .Where(entry => StatementEntryRegex.IsMatch(entry))
            .ToList();
    }

    private async Task _ExecuteAdminAsync(string sql)
    {
        await using var admin = new NpgsqlConnection(fixture.AdminConnectionString);
        await admin.OpenAsync(AbortToken);
        await using var command = new NpgsqlCommand(sql, admin);
        await command.ExecuteNonQueryAsync(AbortToken);
    }

    [GeneratedRegex(@"\n(?!\t)", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex LogEntrySeparatorRegex { get; }

    [GeneratedRegex(
        @"LOG:  (?:statement|execute [^:]*): ",
        RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 1000
    )]
    private static partial Regex StatementEntryRegex { get; }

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
