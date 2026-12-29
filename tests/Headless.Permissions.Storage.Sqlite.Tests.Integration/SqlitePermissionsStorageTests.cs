// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Permissions;
using Headless.Sql.Sqlite;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

[Collection<SqlitePermissionsFixture>]
public sealed class SqlitePermissionsStorageTests(SqlitePermissionsFixture fixture) : TestBase
{
    private const string _Schema = "permissions_sqlite_raw";
    private const int _SqliteConstraintUnique = 2067;
    private const int _SqliteConstraintCheck = 275;

    [Fact]
    public async Task should_enforce_unique_host_permission_grants()
    {
        // given
        await fixture.DropSchemaAsync(_Schema, AbortToken);
        using var host = fixture.CreateHost(_Schema);
        await host.StartAsync(AbortToken);
        var grantRepository = host.Services.GetRequiredService<IPermissionGrantRepository>();
        var first = new PermissionGrantRecord(Guid.NewGuid(), "Users.Delete", "Role", "admin", isGranted: true);
        var duplicate = new PermissionGrantRecord(Guid.NewGuid(), "Users.Delete", "Role", "admin", isGranted: false);

        // when
        await grantRepository.InsertAsync(first, AbortToken);
        var act = () => grantRepository.InsertAsync(duplicate, AbortToken);

        // then
        await act.Should()
            .ThrowAsync<SqliteException>()
            .Where(ex => ex.SqliteExtendedErrorCode == _SqliteConstraintUnique);
    }

    [Fact]
    public async Task should_enforce_every_configured_max_length_check_constraint()
    {
        // given — distinct custom lengths per option so any miswired column fails verification
        await fixture.DropSchemaAsync(_Schema, AbortToken);
        using var host = fixture.CreateHost(_Schema, configureStorage: o =>
        {
            o.PermissionGrantsNameMaxLength = 201;
            o.PermissionGrantsProviderNameMaxLength = 202;
            o.PermissionGrantsProviderKeyMaxLength = 203;
            o.PermissionGrantsTenantIdMaxLength = 204;
            o.PermissionDefinitionsNameMaxLength = 205;
            o.PermissionDefinitionsDisplayNameMaxLength = 206;
            o.PermissionDefinitionsProvidersMaxLength = 207;
            o.PermissionGroupDefinitionsNameMaxLength = 208;
            o.PermissionGroupDefinitionsDisplayNameMaxLength = 209;
        });
        await host.StartAsync(AbortToken);

        // then — every configured option is wired to its exact CHECK constraint in sqlite_schema
        var groupsDdl = await _ReadTableDdlAsync("permission_group_definitions");
        groupsDdl.Should().Contain("""CHECK (length("name") <= 208)""");
        groupsDdl.Should().Contain("""CHECK (length("display_name") <= 209)""");

        var definitionsDdl = await _ReadTableDdlAsync("permission_definitions");
        definitionsDdl.Should().Contain("""CHECK (length("group_name") <= 208)""");
        definitionsDdl.Should().Contain("""CHECK (length("name") <= 205)""");
        definitionsDdl.Should().Contain("""CHECK (length("display_name") <= 206)""");
        definitionsDdl.Should().Contain("""CHECK ("parent_name" IS NULL OR length("parent_name") <= 205)""");
        definitionsDdl.Should().Contain("""CHECK ("providers" IS NULL OR length("providers") <= 207)""");

        var grantsDdl = await _ReadTableDdlAsync("permission_grants");
        grantsDdl.Should().Contain("""CHECK (length("name") <= 201)""");
        grantsDdl.Should().Contain("""CHECK (length("provider_name") <= 202)""");
        grantsDdl.Should().Contain("""CHECK (length("provider_key") <= 203)""");
        grantsDdl.Should().Contain("""CHECK ("tenant_id" IS NULL OR length("tenant_id") <= 204)""");

        var scopesDdl = await _ReadTableDdlAsync("permission_grant_scopes");
        scopesDdl.Should().Contain("""CHECK (length("tenant_id") <= 204)""");
        scopesDdl.Should().Contain("""CHECK (length("provider_name") <= 202)""");
        scopesDdl.Should().Contain("""CHECK (length("provider_key") <= 203)""");

        // when — boundary insert at max length succeeds; max length + 1 fails CHECK constraint at the SQLite layer
        var grantRepository = host.Services.GetRequiredService<IPermissionGrantRepository>();
        await grantRepository.InsertAsync(
            new PermissionGrantRecord(Guid.NewGuid(), new string('p', 201), "Role", "admin", isGranted: true),
            AbortToken
        );

        await using var connection = new SqliteConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);
        await using var command = connection.CreateCommand();
        var table = SqliteDialect.Instance.Quote(SqliteDialect.QualifiedName(_Schema, "permission_grants"));
#pragma warning disable CA2100 // Test SQL over quoted test table identifier.
        command.CommandText =
            $"INSERT INTO {table} (\"id\", \"name\", \"provider_name\", \"provider_key\", \"tenant_id\", \"is_granted\", \"created_at\") "
            + "VALUES (@id, @name, 'Role', 'admin', NULL, 1, '2026-01-01T00:00:00.0000000+00:00');";
#pragma warning restore CA2100
        command.Parameters.AddWithValue("id", Guid.NewGuid().ToString("D"));
        command.Parameters.AddWithValue("name", new string('p', 202));

        var overLimit = () => command.ExecuteNonQueryAsync(AbortToken);

        await overLimit
            .Should()
            .ThrowAsync<SqliteException>()
            .Where(ex => ex.SqliteExtendedErrorCode == _SqliteConstraintCheck);
    }

    [Fact]
    public async Task should_return_pending_task_when_autonomous_write_contends_with_open_sqlite_unit()
    {
        // given
        await fixture.DropSchemaAsync(_Schema, AbortToken);
        using var host = fixture.CreateHost(_Schema);
        await host.StartAsync(AbortToken);
        var grantRepository = host.Services.GetRequiredService<IPermissionGrantRepository>();
        var factory = host.Services.GetRequiredService<IUnitOfWorkFactory>();
        Task? autonomousWrite = null;

        await using var connection = fixture.CreateConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);

        // when — enlisted write holds SQLite's write lock; starting an autonomous write must detach onto the
        // ThreadPool in the repository method itself instead of racing OpenAutonomousAsync completion and
        // synchronously self-deadlocking the calling thread inside BEGIN IMMEDIATE
        for (var i = 0; i < 32; i++)
        {
            await fixture.RunUnitOfWorkAsync(
                factory,
                connection,
                async unit =>
                {
                    await grantRepository.InsertManyEnlistedAsync(
                        unit,
                        [
                            new PermissionGrantRecord(
                                Guid.NewGuid(),
                                $"Enlisted.Grant.{i}",
                                "Role",
                                "admin",
                                isGranted: true
                            ),
                        ],
                        AbortToken
                    );

                    autonomousWrite = grantRepository.InsertAsync(
                        new PermissionGrantRecord(
                            Guid.NewGuid(),
                            $"Autonomous.Grant.{i}",
                            "Role",
                            "editor",
                            isGranted: true
                        ),
                        AbortToken
                    );

                    autonomousWrite
                        .IsCompleted.Should()
                        .BeFalse(
                            "the repository must detach SQLite work onto the ThreadPool before waiting on the active unit's write lock"
                        );
                },
                AbortToken
            );

            await autonomousWrite!;
        }

        // then — both writes committed cleanly
        (await grantRepository.FindAsync("Enlisted.Grant.31", "Role", "admin", AbortToken)).Should().NotBeNull();
        (await grantRepository.FindAsync("Autonomous.Grant.31", "Role", "editor", AbortToken)).Should().NotBeNull();
    }

    private async Task<string> _ReadTableDdlAsync(string tableName)
    {
        await using var connection = new SqliteConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT sql FROM sqlite_schema WHERE type = 'table' AND name = @table";
        command.Parameters.AddWithValue("table", SqliteDialect.QualifiedName(_Schema, tableName));

        return (string)(await command.ExecuteScalarAsync(AbortToken))!;
    }
}
