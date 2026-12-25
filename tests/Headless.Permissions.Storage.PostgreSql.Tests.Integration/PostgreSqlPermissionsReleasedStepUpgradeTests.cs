// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Hosting.Schema;
using Headless.Permissions;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Tests;

/// <summary>
/// A database a released build provisioned: 0.64.0 shipped the index step with a grant index on the provider alone,
/// 0.65.0 through 0.68.0 shipped the same step edited to lead that index with the tenant, and 0.69.0 shipped step 3
/// before the advisory-metadata columns step. Each verifies and provisions cleanly to the current schema, keeping
/// existing rows intact with default advisory metadata.
/// </summary>
[Collection<PostgreSqlPermissionsFixture>]
public sealed class PostgreSqlPermissionsReleasedStepUpgradeTests(PostgreSqlPermissionsFixture fixture) : TestBase
{
    private const string _IndexesStep = "2";
    private const string _TenantProviderIndexStep = "3";
    private const string _AdvisoryMetadataStep = "4";
    private const string _ScopesStep = "5";

    [Theory]
    [InlineData("0.64.0")]
    [InlineData("0.65.0")]
    [InlineData("0.69.0")]
    public async Task should_verify_and_provision_a_database_a_released_build_provisioned(string release)
    {
        // given: a database at the steps the release shipped, containing a legacy definition row
        var schema = $"perm_up_{Guid.NewGuid():N}"[..24];
        await using var provider = _Services(schema);
        var current = provider.GetRequiredService<SchemaContribution>();
        var shipped = _Shipped(current, release);
        string[] expectedMissing = string.Equals(release, "0.69.0", StringComparison.Ordinal)
            ? [_AdvisoryMetadataStep, _ScopesStep]
            : [_TenantProviderIndexStep, _AdvisoryMetadataStep, _ScopesStep];

        try
        {
            await new SchemaRunner([shipped]).ApplyAsync(AbortToken);
            await _InsertLegacyDefinitionAsync(schema);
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
            // the provider index leads with the tenant, and the legacy row reads back with default advisory metadata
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
            (await _IndexColumnsAsync(schema, "ix_permission_grants_tenant_id_provider_name_provider_key"))
                .Should()
                .Equal("tenant_id", "provider_name", "provider_key");
            (await _IndexColumnsAsync(schema, "ix_permission_grants_provider_name_provider_key")).Should().BeEmpty();

            var repository = provider.GetRequiredService<IPermissionDefinitionRecordRepository>();
            var stored = (await repository.GetPermissionsListAsync(AbortToken)).Should().ContainSingle().Subject;
            stored.Name.Should().Be("Legacy.Read");
            stored.IsSecurityCritical.Should().BeFalse();
            stored.DependsOn.Should().BeNull();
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
            setup.UsePostgreSql(fixture.ConnectionString);
        });

        return services.BuildServiceProvider();
    }

    // The contribution as the release built it: 0.69.0 omits steps 4 and 5; 0.64.0 and 0.65.0 omit steps 3 to 5, and
    // 0.65.0 shipped step 2 with the tenant-led provider index in place of the 0.64.0 one.
    private static SchemaContribution _Shipped(SchemaContribution current, string release)
    {
        HashSet<string> omitted = string.Equals(release, "0.69.0", StringComparison.Ordinal)
            ? [with(StringComparer.Ordinal), _AdvisoryMetadataStep, _ScopesStep]
            : [with(StringComparer.Ordinal), _TenantProviderIndexStep, _AdvisoryMetadataStep, _ScopesStep];

        var steps = current.Steps.Where(s => !omitted.Contains(s.Version)).ToList();

        if (string.Equals(release, "0.65.0", StringComparison.Ordinal))
        {
            var index = steps.FindIndex(static s => string.Equals(s.Version, _IndexesStep, StringComparison.Ordinal));
            var restored = steps[index];
            var edited = restored
                .Sql.Replace(
                    "\"ix_permission_grants_provider_name_provider_key\"",
                    "\"ix_permission_grants_tenant_id_provider_name_provider_key\"",
                    StringComparison.Ordinal
                )
                .Replace(
                    """("provider_name", "provider_key");""",
                    """("tenant_id", "provider_name", "provider_key");""",
                    StringComparison.Ordinal
                );
            edited.Should().NotBe(restored.Sql);
            restored.SupersededChecksums.Should().Contain(SchemaRunnerChecksum.ForSql(edited));
            steps[index] = new SchemaStep(restored.Version, restored.Description, edited);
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
            INSERT INTO "{{schema}}"."permission_definitions"
                ("id", "group_name", "name", "display_name", "is_enabled", "parent_name", "providers", "extra_properties")
            VALUES
                ('{{Guid.NewGuid()}}', 'Legacy', 'Legacy.Read', 'Legacy Read', TRUE, NULL, NULL, '{}');
            """
        );
    }

    private async Task _ExecuteAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(AbortToken);
    }

    private async Task<IReadOnlyList<string>> _IndexColumnsAsync(string schema, string indexName)
    {
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);
        await using var command = new NpgsqlCommand(
            """
            SELECT a.attname
            FROM pg_index i
            JOIN pg_class c ON c.oid = i.indexrelid
            JOIN pg_namespace n ON n.oid = c.relnamespace
            JOIN unnest(i.indkey) WITH ORDINALITY AS k(attnum, ord) ON true
            JOIN pg_attribute a ON a.attrelid = i.indrelid AND a.attnum = k.attnum
            WHERE n.nspname = @schema AND c.relname = @index AND k.ord <= i.indnkeyatts
            ORDER BY k.ord;
            """,
            connection
        );
        command.Parameters.AddWithValue("schema", schema);
        command.Parameters.AddWithValue("index", indexName);
        await using var reader = await command.ExecuteReaderAsync(AbortToken);
        var columns = new List<string>();

        while (await reader.ReadAsync(AbortToken))
        {
            columns.Add(reader.GetString(0));
        }

        return columns;
    }
}
