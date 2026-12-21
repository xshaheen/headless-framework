// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Hosting.Schema;
using Headless.Permissions;
using Headless.Testing.Tests;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>
/// A database a released build provisioned: 0.64.0 shipped the table and ordinal-scope steps with a grant index on the
/// provider alone, and 0.65.0 through 0.68.0 shipped both steps edited to lead that index with the tenant. Both verify,
/// and provisioning leaves the tenant-led index, and only it, on both.
/// </summary>
[Collection<SqlServerPermissionsFixture>]
public sealed class SqlServerPermissionsReleasedStepUpgradeTests(SqlServerPermissionsFixture fixture) : TestBase
{
    private const string _TablesStep = "1";
    private const string _OrdinalScopeStep = "2";
    private const string _TenantProviderIndexStep = "3";
    private const string _TenantProviderIndex = "IX_PermissionGrants_TenantId_ProviderName_ProviderKey";
    private const string _ProviderIndex = "IX_PermissionGrants_ProviderName_ProviderKey";

    [Theory]
    [InlineData("0.64.0")]
    [InlineData("0.65.0")]
    public async Task should_verify_and_provision_a_database_a_released_build_provisioned(string release)
    {
        // given: a database at the steps the release shipped
        var schema = $"perm_up_{Guid.NewGuid():N}"[..24];
        await using var provider = _Services(schema);
        var current = provider.GetRequiredService<SchemaContribution>();
        var shipped = _Shipped(current, release);

        try
        {
            await new SchemaRunner([shipped]).ApplyAsync(AbortToken);
            var runner = new SchemaRunner([current]);

            // when
            var before = await runner.VerifyAsync(AbortToken);
            var provisioned = await runner.ApplyAsync(AbortToken);
            var after = await runner.RunAsync(SchemaRunnerMode.Verify, AbortToken);

            // The runner re-runs a step after a race and an exported script may run twice, so the step runs again
            // on its own result.
            await _ExecuteAsync(
                current
                    .Steps.Single(static s =>
                        string.Equals(s.Version, _TenantProviderIndexStep, StringComparison.Ordinal)
                    )
                    .Sql
            );

            // then: the release's history holds no changed step, provisioning adds the index step alone, and the
            // provider index leads with the tenant
            before
                .Should()
                .ContainSingle()
                .Which.Should()
                .Match<SchemaMismatch>(m =>
                    m.Kind == SchemaMismatchKind.Missing && m.Version == _TenantProviderIndexStep
                );
            provisioned.Mismatches.Should().BeEmpty();
            provisioned
                .AppliedSteps.Should()
                .Equal(new SchemaAppliedStep(schema, current.Feature, _TenantProviderIndexStep));
            after.Should().BeEmpty();
            (await _IndexColumnsAsync(schema, _TenantProviderIndex))
                .Should()
                .Equal("TenantId", "ProviderName", "ProviderKey");
            (await _IndexColumnsAsync(schema, _ProviderIndex)).Should().BeEmpty();
        }
        finally
        {
            await fixture.DropSchemaAsync(schema, CancellationToken.None);
        }
    }

    private ServiceProvider _Services(string schema)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessPermissions(setup =>
        {
            setup.ConfigureStorage(options => options.Schema = schema);
            setup.UseSqlServer(fixture.ConnectionString);
        });

        return services.BuildServiceProvider();
    }

    // The contribution as the release built it: no tenant-index step, and, from 0.65.0, the table and ordinal-scope
    // steps with the tenant-led provider index they shipped in place of the 0.64.0 one.
    private static SchemaContribution _Shipped(SchemaContribution current, string release)
    {
        var steps = current
            .Steps.Where(static s => !string.Equals(s.Version, _TenantProviderIndexStep, StringComparison.Ordinal))
            .ToList();

        if (!string.Equals(release, "0.64.0", StringComparison.Ordinal))
        {
            _Edit(steps, _TablesStep, sql =>
                sql.Replace(_ProviderIndex, _TenantProviderIndex, StringComparison.Ordinal)
                    .Replace(
                        "([ProviderName] ASC, [ProviderKey] ASC);",
                        "([TenantId] ASC, [ProviderName] ASC, [ProviderKey] ASC);",
                        StringComparison.Ordinal
                    )
            );
            _Edit(steps, _OrdinalScopeStep, sql =>
            {
                var table = $"[{current.Schema}].[PermissionGrants]";

                return sql.Replace(
                        "DROP INDEX IF EXISTS [IX_PermissionGrants_TenantId_Name_",
                        $"DROP INDEX IF EXISTS [{_TenantProviderIndex}] ON {table};\nDROP INDEX IF EXISTS [IX_PermissionGrants_TenantId_Name_",
                        StringComparison.Ordinal
                    )
                    .Replace(
                        "CREATE UNIQUE NONCLUSTERED INDEX [IX_PermissionGrants_TenantId_Name_",
                        $"CREATE NONCLUSTERED INDEX [{_TenantProviderIndex}] ON {table} ([TenantId] ASC, [ProviderName] ASC, [ProviderKey] ASC);\nCREATE UNIQUE NONCLUSTERED INDEX [IX_PermissionGrants_TenantId_Name_",
                        StringComparison.Ordinal
                    );
            });
        }

        return new SchemaContribution(
            current.Feature,
            current.Dialect,
            current.CreateConnection,
            current.Schema,
            steps,
            hostStateTables: current.HostStateTables,
            objects: current.Objects
        );
    }

    private static void _Edit(List<SchemaStep> steps, string version, Func<string, string> edit)
    {
        var index = steps.FindIndex(s => string.Equals(s.Version, version, StringComparison.Ordinal));
        var restored = steps[index];
        var edited = edit(restored.Sql);
        edited.Should().NotBe(restored.Sql);
        restored.SupersededChecksums.Should().Contain(SchemaRunnerChecksum.ForSql(edited));
        steps[index] = new SchemaStep(restored.Version, restored.Description, edited);
    }

    private async Task _ExecuteAsync(string sql)
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);
        await using var command = new SqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(AbortToken);
    }

    private async Task<IReadOnlyList<string>> _IndexColumnsAsync(string schema, string indexName)
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);
        await using var command = new SqlCommand(
            """
            SELECT c.name
            FROM sys.indexes i
            JOIN sys.index_columns ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.key_ordinal > 0
            JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
            WHERE i.name = @index AND i.object_id = OBJECT_ID(QUOTENAME(@schema) + N'.PermissionGrants')
            ORDER BY ic.key_ordinal;
            """,
            connection
        );
        command.Parameters.AddWithValue("@schema", schema);
        command.Parameters.AddWithValue("@index", indexName);
        await using var reader = await command.ExecuteReaderAsync(AbortToken);
        var columns = new List<string>();

        while (await reader.ReadAsync(AbortToken))
        {
            columns.Add(reader.GetString(0));
        }

        return columns;
    }
}
