// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using Headless.AuditLog;
using Headless.AuditLog.PostgreSql;
using Headless.Authentication;
using Headless.Authentication.PostgreSql;
using Headless.Caching;
using Headless.Coordination;
using Headless.Coordination.PostgreSql;
using Headless.DistributedLocks;
using Headless.DistributedLocks.PostgreSql;
using Headless.Encryption;
using Headless.Encryption.PostgreSql;
using Headless.Features;
using Headless.Features.PostgreSql;
using Headless.Fencing;
using Headless.Fencing.PostgreSql;
using Headless.Hosting.Schema;
using Headless.Idempotency;
using Headless.Idempotency.PostgreSql;
using Headless.Messaging;
using Headless.Messaging.Storage.PostgreSql;
using Headless.Notifications;
using Headless.Notifications.PostgreSql;
using Headless.Permissions;
using Headless.Permissions.PostgreSql;
using Headless.Search;
using Headless.Search.PostgreSql;
using Headless.Sequences;
using Headless.Sequences.PostgreSql;
using Headless.Settings;
using Headless.Settings.PostgreSql;
using Headless.Sql;
using Headless.Sql.PostgreSql;
using Headless.Tabular;
using Headless.Tabular.Imports.PostgreSql;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Tests;

public sealed class PostgreSqlSharedDataSourceInheritanceTests : TestBase
{
    [Fact]
    public async Task should_inherit_shared_password_stripped_datasource_and_group_schema_contributions_into_one_database()
    {
        await using var dataSource = NpgsqlDataSource.Create(
            "Host=localhost;Port=5432;Database=shared_ds_db;Username=app;Password=secret;Persist Security Info=false"
        );

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        services.AddHeadlessCaching(setup => setup.UseInMemory());
        services.AddUnitOfWork();
        services.AddPostgreSqlSql(dataSource);
        services.AddHeadlessAuditLog(setup => setup.UsePostgreSql());
        services.AddHeadlessAuthentication(setup => setup.UsePostgreSql());
        services.AddHeadlessCoordination(setup => setup.UsePostgreSql());
        services.AddHeadlessDistributedLocks(setup => setup.UsePostgreSql());
        services.AddHeadlessEncryption(setup =>
            setup
                .UseLocalKey(static options =>
                {
                    options.Keys["test"] = Convert.ToBase64String(new byte[32]);
                    options.ActiveKeyId = "test";
                })
                .UsePostgreSql()
        );
        services.AddHeadlessFeatures(setup => setup.UsePostgreSql());
        services.AddHeadlessFencing(setup => setup.UsePostgreSql());
        services.AddHeadlessIdempotency(setup => setup.UsePostgreSql());
        services.AddHeadlessMessaging(setup => setup.UsePostgreSql());
        services.AddHeadlessNotifications(setup => setup.UsePostgreSql().UseMessagingDelivery());
        services.AddHeadlessPermissions(setup => setup.UsePostgreSql());
        services.AddHeadlessSearch(setup => setup.UsePostgreSql().AddArabicSearch().AddLocalizedTextSearch());
        services.AddHeadlessSequences(setup => setup.UsePostgreSql());
        services.AddHeadlessSettings(setup => setup.UsePostgreSql());
        services.AddHeadlessTabularImports(setup => setup.UsePostgreSql());

        await using (var provider = services.BuildServiceProvider())
        {
            provider
                .GetRequiredService<IOptions<PostgreSqlAuditLogOptions>>()
                .Value.DataSource.Should()
                .BeSameAs(dataSource);
            provider
                .GetRequiredService<IOptions<PostgreSqlAuthenticationOptions>>()
                .Value.DataSource.Should()
                .BeSameAs(dataSource);
            provider
                .GetRequiredService<IOptions<PostgreSqlCoordinationOptions>>()
                .Value.DataSource.Should()
                .BeSameAs(dataSource);
            provider
                .GetRequiredService<IOptions<PostgreSqlDistributedLockOptions>>()
                .Value.DataSource.Should()
                .BeSameAs(dataSource);
            provider
                .GetRequiredService<IOptions<PostgreSqlEncryptionKeyStoreOptions>>()
                .Value.DataSource.Should()
                .BeSameAs(dataSource);
            provider
                .GetRequiredService<IOptions<PostgreSqlFeaturesOptions>>()
                .Value.DataSource.Should()
                .BeSameAs(dataSource);
            provider
                .GetRequiredService<IOptions<PostgreSqlFencingOptions>>()
                .Value.DataSource.Should()
                .BeSameAs(dataSource);
            provider
                .GetRequiredService<IOptions<PostgreSqlIdempotencyOptions>>()
                .Value.DataSource.Should()
                .BeSameAs(dataSource);
            provider
                .GetRequiredService<IOptions<PostgreSqlMessagingOptions>>()
                .Value.DataSource.Should()
                .BeSameAs(dataSource);
            provider
                .GetRequiredService<IOptions<PostgreSqlNotificationsOptions>>()
                .Value.DataSource.Should()
                .BeSameAs(dataSource);
            provider
                .GetRequiredService<IOptions<PostgreSqlPermissionsOptions>>()
                .Value.DataSource.Should()
                .BeSameAs(dataSource);
            provider
                .GetRequiredService<IOptions<PostgreSqlSearchOptions>>()
                .Value.DataSource.Should()
                .BeSameAs(dataSource);
            provider
                .GetRequiredService<IOptions<PostgreSqlSequencesOptions>>()
                .Value.DataSource.Should()
                .BeSameAs(dataSource);
            provider
                .GetRequiredService<IOptions<PostgreSqlSettingsOptions>>()
                .Value.DataSource.Should()
                .BeSameAs(dataSource);
            provider
                .GetRequiredService<IOptions<PostgreSqlTabularOptions>>()
                .Value.DataSource.Should()
                .BeSameAs(dataSource);

            // Resolve runtime stores before disposing the container to confirm none fails validation or takes
            // ownership of the caller's NpgsqlDataSource.
            provider.GetRequiredService<IAuditLogStore>().Should().NotBeNull();
            provider.GetRequiredService<IChallengeStore>().Should().NotBeNull();
            provider.GetRequiredService<ISessionStore>().Should().NotBeNull();
            provider.GetRequiredService<ITotpStore>().Should().NotBeNull();
            provider.GetRequiredService<INodeMembership>().Should().NotBeNull();
            provider.GetRequiredService<IDistributedLock>().Should().NotBeNull();
            provider.GetRequiredService<IDataKeyStore>().Should().NotBeNull();
            provider.GetRequiredService<ILeaseStore>().Should().NotBeNull();
            provider.GetRequiredService<IIdempotentOperations>().Should().NotBeNull();
            provider.GetRequiredService<Headless.Messaging.Persistence.IDataStorage>().Should().NotBeNull();
            provider.GetRequiredService<INotificationLedgerInspector>().Should().NotBeNull();
            provider.GetRequiredService<ITabularImportInspector>().Should().NotBeNull();
            provider.GetRequiredService<ISequenceGenerator>().Should().NotBeNull();
            provider.GetRequiredService<ISettingManager>().Should().NotBeNull();
            provider.GetRequiredService<IPermissionManager>().Should().NotBeNull();
            provider.GetRequiredService<IFeatureManager>().Should().NotBeNull();

            var contributions = provider.GetServices<SchemaContribution>().ToList();
            contributions.Should().HaveCountGreaterThanOrEqualTo(15);

            var identities = new HashSet<string>(StringComparer.Ordinal);
            foreach (var contribution in contributions)
            {
                await using var connection = contribution.CreateConnection();
                connection.Should().BeOfType<NpgsqlConnection>();
                connection.State.Should().Be(ConnectionState.Closed);
                identities.Add(contribution.Dialect.DatabaseIdentity(connection));
            }

            identities.Should().ContainSingle();
        }

        // Caller retains ownership after DI disposal (including all resolved store singletons).
        await using var afterDispose = dataSource.CreateConnection();
        afterDispose.State.Should().Be(ConnectionState.Closed);
    }
}
