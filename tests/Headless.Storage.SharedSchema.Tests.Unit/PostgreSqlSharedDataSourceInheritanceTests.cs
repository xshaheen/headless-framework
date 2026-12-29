// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using Headless.AuditLog;
using Headless.AuditLog.PostgreSql;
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
        services.AddHeadlessCoordination(setup => setup.UsePostgreSql());
        services.AddHeadlessDistributedLocks(setup => setup.UsePostgreSql());
        services.AddHeadlessEncryption(setup => setup.UseLocalKey(static _ => { }).UsePostgreSql());
        services.AddHeadlessFeatures(setup => setup.UsePostgreSql());
        services.AddHeadlessFencing(setup => setup.UsePostgreSql());
        services.AddHeadlessIdempotency(setup => setup.UsePostgreSql());
        services.AddHeadlessMessaging(setup => setup.UsePostgreSql());
        services.AddHeadlessPermissions(setup => setup.UsePostgreSql());
        services.AddHeadlessSearch(setup => setup.UsePostgreSql().AddArabicSearch().AddLocalizedTextSearch());
        services.AddHeadlessSequences(setup => setup.UsePostgreSql());
        services.AddHeadlessSettings(setup => setup.UsePostgreSql());

        await using (var provider = services.BuildServiceProvider())
        {
            provider
                .GetRequiredService<IOptions<PostgreSqlAuditLogOptions>>()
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

            var contributions = provider.GetServices<SchemaContribution>().ToList();
            contributions.Should().HaveCountGreaterThanOrEqualTo(12);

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

        // Caller retains ownership after DI disposal.
        await using var afterDispose = dataSource.CreateConnection();
        afterDispose.State.Should().Be(ConnectionState.Closed);
    }
}
