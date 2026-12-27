// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Hosting.Schema;
using Headless.Permissions;
using Headless.Testing.Tests;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>
/// A database a released build provisioned: 0.64.0 shipped the table and ordinal-scope steps with a grant index on the
/// provider alone, 0.65.0 through 0.68.0 shipped both steps edited to lead that index with the tenant, 0.69.0
/// shipped step 3 before the advisory-metadata columns step, and 0.80.0 shipped that step before provider keys compared
/// ordinally. Each verifies and provisions cleanly to the current schema, keeping existing rows intact with default advisory metadata.
/// </summary>
[Collection<SqlServerPermissionsFixture>]
public sealed class SqlServerPermissionsReleasedStepUpgradeTests(SqlServerPermissionsFixture fixture) : TestBase
{
    private const string _TablesStep = "1";
    private const string _OrdinalScopeStep = "2";
    private const string _TenantProviderIndexStep = "3";
    private const string _AdvisoryMetadataStep = "4";
    private const string _OrdinalProviderKeyStep = "5";
    private const string _ScopesStep = "6";
    private const string _OrdinalNamesStep = "7";
    private const string _TenantProviderIndex = "IX_PermissionGrants_TenantId_ProviderName_ProviderKey";
    private const string _ProviderIndex = "IX_PermissionGrants_ProviderName_ProviderKey";

    [Theory]
    [InlineData("0.64.0")]
    [InlineData("0.65.0")]
    [InlineData("0.69.0")]
    [InlineData("0.80.0")]
    public async Task should_verify_and_provision_a_database_a_released_build_provisioned(string release)
    {
        // given: a database at the steps the release shipped, containing a legacy definition row and grant
        var schema = $"perm_up_{Guid.NewGuid():N}"[..24];
        await using var provider = _Services(schema);
        var current = provider.GetRequiredService<SchemaContribution>();
        var shipped = _Shipped(current, release);
        var expectedMissing = _MissingSteps(release);

        try
        {
            await new SchemaRunner([shipped]).ApplyAsync(AbortToken);
            await _InsertLegacyDefinitionAsync(schema);
            await _InsertLegacyGrantAsync(schema);
            var runner = new SchemaRunner([current]);

            // when
            var before = await runner.VerifyAsync(AbortToken);
            var provisioned = await runner.ApplyAsync(AbortToken);
            var after = await runner.RunAsync(SchemaRunnerMode.Verify, AbortToken);

            // The runner re-runs a step after a race and an exported script may run twice, so each newly applied step
            // must be idempotent on its own result.
            foreach (var stepVersion in expectedMissing)
            {
                await _ExecuteAsync(
                    current.Steps.Single(s => string.Equals(s.Version, stepVersion, StringComparison.Ordinal)).Sql
                );
            }

            // then: the release's history holds no changed step, provisioning adds only the missing steps,
            // the provider index leads with the tenant, provider keys compare ordinally, and the legacy rows read back
            before
                .Should()
                .AllSatisfy(m => m.Kind.Should().Be(SchemaMismatchKind.Missing))
                .And.Subject.Select(static m => m.Version)
                .Should()
                .Equal(expectedMissing);
            provisioned.Mismatches.Should().BeEmpty();
            provisioned
                .AppliedSteps.Should()
                .Equal(expectedMissing.Select(v => new SchemaAppliedStep(schema, current.Feature, v)));
            after.Should().BeEmpty();
            (await _IndexColumnsAsync(schema, _TenantProviderIndex))
                .Should()
                .Equal("TenantId", "ProviderName", "ProviderKey");
            (await _IndexColumnsAsync(schema, _ProviderIndex)).Should().BeEmpty();
            (await _IndexColumnsAsync(schema, "IX_PermissionGrants_TenantId_Name_ProviderName_ProviderKey"))
                .Should()
                .Equal("TenantId", "Name", "ProviderName", "ProviderKey");
            (await _IndexColumnsAsync(schema, "IX_PermissionGrants_Name_ProviderName_ProviderKey_NoTenant"))
                .Should()
                .Equal("Name", "ProviderName", "ProviderKey");

            var repository = provider.GetRequiredService<IPermissionDefinitionRecordRepository>();
            var stored = (await repository.GetPermissionsListAsync(AbortToken)).Should().ContainSingle().Subject;
            stored.Name.Should().Be("Legacy.Read");
            stored.IsSecurityCritical.Should().BeFalse();
            stored.DependsOn.Should().BeNull();

            var grants = provider.GetRequiredService<IPermissionGrantRepository>();
            var grant = await grants.FindAsync("Legacy.Read", "Role", "admin", AbortToken);
            grant.Should().NotBeNull();
            grant!.IsGranted.Should().BeTrue();
            (await grants.FindAsync("Legacy.Read", "Role", "Admin", AbortToken)).Should().BeNull();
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

    private static string[] _MissingSteps(string release) =>
        release switch
        {
            "0.80.0" => [_OrdinalProviderKeyStep, _ScopesStep, _OrdinalNamesStep],
            "0.69.0" => [_AdvisoryMetadataStep, _OrdinalProviderKeyStep, _ScopesStep, _OrdinalNamesStep],
            _ =>
            [
                _TenantProviderIndexStep,
                _AdvisoryMetadataStep,
                _OrdinalProviderKeyStep,
                _ScopesStep,
                _OrdinalNamesStep,
            ],
        };

    // The contribution as the release built it: each release omits the steps added after it, and
    // 0.65.0 shipped steps 1 and 2 with the tenant-led provider index in place of the 0.64.0 one.
    private static SchemaContribution _Shipped(SchemaContribution current, string release)
    {
        var omitted = _MissingSteps(release);
        var steps = current.Steps.Where(s => !omitted.Contains(s.Version, StringComparer.Ordinal)).ToList();

        if (string.Equals(release, "0.65.0", StringComparison.Ordinal))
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

    private async Task _InsertLegacyDefinitionAsync(string schema)
    {
        await _ExecuteAsync(
            $$"""
            INSERT INTO [{{schema}}].[PermissionDefinitions]
                ([Id], [GroupName], [Name], [DisplayName], [IsEnabled], [ParentName], [Providers], [ExtraProperties])
            VALUES
                ('{{Guid.NewGuid()}}', N'Legacy', N'Legacy.Read', N'Legacy Read', CAST(1 AS bit), NULL, NULL, N'{}');
            """
        );
    }

    private async Task _InsertLegacyGrantAsync(string schema)
    {
        await _ExecuteAsync(
            $$"""
            INSERT INTO [{{schema}}].[PermissionGrants]
                ([Id], [Name], [ProviderName], [ProviderKey], [TenantId], [IsGranted], [CreatedAt])
            VALUES
                ('{{Guid.NewGuid()}}', N'Legacy.Read', N'Role', N'admin', NULL, CAST(1 AS bit), SYSDATETIMEOFFSET());
            """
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
