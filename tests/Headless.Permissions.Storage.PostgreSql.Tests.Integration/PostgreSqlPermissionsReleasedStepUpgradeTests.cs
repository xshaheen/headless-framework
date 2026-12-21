// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Hosting.Schema;
using Headless.Permissions;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Tests;

/// <summary>
/// A database a released build provisioned: 0.64.0 shipped the index step with a grant index on the provider alone,
/// and 0.65.0 through 0.68.0 shipped the same step edited to lead that index with the tenant. Both verify, and
/// provisioning leaves the tenant-led index, and only it, on both.
/// </summary>
[Collection<PostgreSqlPermissionsFixture>]
public sealed class PostgreSqlPermissionsReleasedStepUpgradeTests(PostgreSqlPermissionsFixture fixture) : TestBase
{
    private const string _IndexesStep = "2";
    private const string _TenantProviderIndexStep = "3";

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
            (await _IndexColumnsAsync(schema, "ix_permission_grants_tenant_id_provider_name_provider_key"))
                .Should()
                .Equal("tenant_id", "provider_name", "provider_key");
            (await _IndexColumnsAsync(schema, "ix_permission_grants_provider_name_provider_key")).Should().BeEmpty();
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

    // The contribution as the release built it: no tenant-index step, and, from 0.65.0, the index step with the
    // tenant-led provider index it shipped in place of the 0.64.0 one.
    private static SchemaContribution _Shipped(SchemaContribution current, string release)
    {
        var steps = current
            .Steps.Where(static s => !string.Equals(s.Version, _TenantProviderIndexStep, StringComparison.Ordinal))
            .ToList();

        if (!string.Equals(release, "0.64.0", StringComparison.Ordinal))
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
