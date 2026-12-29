// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Settings;
using Headless.Sql.Sqlite;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

[Collection<SqliteSettingsFixture>]
public sealed class SqliteSettingsStorageTests(SqliteSettingsFixture fixture) : TestBase
{
    private const string _Schema = "settings_sqlite_raw";
    private const int _SqliteConstraintUnique = 2067;
    private const int _SqliteConstraintCheck = 275;

    [Fact]
    public async Task should_reject_duplicate_setting_values_when_provider_key_is_null()
    {
        // given
        await fixture.DropSchemaAsync(_Schema, AbortToken);
        using var host = fixture.CreateHost(_Schema);
        await host.StartAsync(AbortToken);
        var repository = host.Services.GetRequiredService<ISettingValueRecordRepository>();
        var first = new SettingValueRecord(Guid.NewGuid(), "Theme", "Dark", "Global", null);
        var duplicate = new SettingValueRecord(Guid.NewGuid(), "Theme", "Light", "Global", null);
        await repository.InsertAsync(first, AbortToken);

        // when
        var act = () => repository.InsertAsync(duplicate, AbortToken);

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
        using var host = fixture.CreateHost(_Schema, configureServices: services =>
            services.Configure<SettingsStorageOptions>(o =>
            {
                o.SettingValuesNameMaxLength = 201;
                o.SettingValuesValueMaxLength = 202;
                o.SettingValuesProviderNameMaxLength = 203;
                o.SettingValuesProviderKeyMaxLength = 204;
                o.SettingDefinitionsNameMaxLength = 205;
                o.SettingDefinitionsDisplayNameMaxLength = 206;
                o.SettingDefinitionsDescriptionMaxLength = 207;
                o.SettingDefinitionsDefaultValueMaxLength = 208;
                o.SettingDefinitionsProvidersMaxLength = 209;
            })
        );
        await host.StartAsync(AbortToken);

        // then — every configured option is wired to its exact CHECK constraint in sqlite_schema
        var definitionsDdl = await _ReadTableDdlAsync("setting_definitions");
        definitionsDdl.Should().Contain("""CHECK (length("name") <= 205)""");
        definitionsDdl.Should().Contain("""CHECK (length("display_name") <= 206)""");
        definitionsDdl.Should().Contain("""CHECK ("description" IS NULL OR length("description") <= 207)""");
        definitionsDdl.Should().Contain("""CHECK ("default_value" IS NULL OR length("default_value") <= 208)""");
        definitionsDdl.Should().Contain("""CHECK ("providers" IS NULL OR length("providers") <= 209)""");

        var valuesDdl = await _ReadTableDdlAsync("setting_values");
        valuesDdl.Should().Contain("""CHECK (length("name") <= 201)""");
        valuesDdl.Should().Contain("""CHECK (length("value") <= 202)""");
        valuesDdl.Should().Contain("""CHECK (length("provider_name") <= 203)""");
        valuesDdl.Should().Contain("""CHECK ("provider_key" IS NULL OR length("provider_key") <= 204)""");

        var scopesDdl = await _ReadTableDdlAsync("setting_value_scopes");
        scopesDdl.Should().Contain("""CHECK (length("provider_name") <= 203)""");
        scopesDdl.Should().Contain("""CHECK (length("provider_key") <= 204)""");

        // when — boundary insert at max length succeeds; max length + 1 fails CHECK constraint
        var repository = host.Services.GetRequiredService<ISettingValueRecordRepository>();
        await repository.InsertAsync(
            new SettingValueRecord(Guid.NewGuid(), "Boundary.Ok", new string('v', 202), "Tenant", "t1"),
            AbortToken
        );

        var overLimit = () =>
            repository.InsertAsync(
                new SettingValueRecord(Guid.NewGuid(), "Boundary.TooLong", new string('v', 203), "Tenant", "t1"),
                AbortToken
            );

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
        var repository = host.Services.GetRequiredService<ISettingValueRecordRepository>();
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
                    await repository.SaveEnlistedAsync(
                        unit,
                        [new SettingValueRecord(Guid.NewGuid(), $"Enlisted.Setting.{i}", "1", "Tenant", "t1")],
                        [],
                        [],
                        AbortToken
                    );

                    autonomousWrite = repository.InsertAsync(
                        new SettingValueRecord(Guid.NewGuid(), $"Autonomous.Setting.{i}", "2", "Tenant", "t2"),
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
        var enlisted = await repository.FindAsync("Enlisted.Setting.31", "Tenant", "t1", AbortToken);
        enlisted.Should().NotBeNull();
        enlisted!.Value.Should().Be("1");

        var autonomous = await repository.FindAsync("Autonomous.Setting.31", "Tenant", "t2", AbortToken);
        autonomous.Should().NotBeNull();
        autonomous!.Value.Should().Be("2");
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
