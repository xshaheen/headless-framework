// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Hosting;
using Headless.Hosting.Schema;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Tests;

[Collection<PostgreSqlAuthenticationFixture>]
public sealed class PostgreSqlAuthenticationConformanceTests(PostgreSqlAuthenticationFixture fixture)
    : AuthenticationConformanceTests<PostgreSqlAuthenticationFixture>(fixture)
{
    [Fact]
    public async Task should_provision_and_verify_schema_idempotently()
    {
        await using var host = await CreateHostAsync();
        var runner = new SchemaRunner(host.Services.GetServices<SchemaContribution>());

        // Re-running ApplyAsync must be idempotent and VerifyAsync must report no issues.
        await runner.ApplyAsync(AbortToken);
        var issues = await runner.VerifyAsync(AbortToken);
        issues.Should().BeEmpty();
    }

    [Fact]
    public async Task should_use_timestamp_indexes_for_all_session_and_challenge_retention_arms()
    {
        await using var host = await CreateHostAsync();
        await using var connection = new NpgsqlConnection(Fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);

        await using (var off = new NpgsqlCommand("SET enable_seqscan = off;", connection))
        {
            await off.ExecuteNonQueryAsync(AbortToken);
        }

        var schema = HeadlessStorageDefaults.Schema;
        var sessions = $"\"{schema}\".\"{host.SessionsTable}\"";
        var challenges = $"\"{schema}\".\"{host.ChallengesTable}\"";

        var cases = new (string Sql, string ExpectedIndex)[]
        {
            (
                $"SELECT session_id FROM {sessions} WHERE revoked_at IS NULL AND idle_expires_at <= clock_timestamp() - interval '7 days' LIMIT 500 FOR UPDATE SKIP LOCKED",
                $"ix_{host.SessionsTable}_idle_expires_at"
            ),
            (
                $"SELECT session_id FROM {sessions} WHERE revoked_at IS NULL AND absolute_expires_at <= clock_timestamp() - interval '7 days' LIMIT 500 FOR UPDATE SKIP LOCKED",
                $"ix_{host.SessionsTable}_absolute_expires_at"
            ),
            (
                $"SELECT session_id FROM {sessions} WHERE revoked_at IS NOT NULL AND revoked_at <= clock_timestamp() - interval '7 days' LIMIT 500 FOR UPDATE SKIP LOCKED",
                $"ix_{host.SessionsTable}_revoked_at"
            ),
            (
                $"SELECT challenge_id FROM {challenges} WHERE consumed_at IS NULL AND revoked_at IS NULL AND expires_at <= clock_timestamp() LIMIT 500 FOR UPDATE SKIP LOCKED",
                $"ix_{host.ChallengesTable}_expires_at"
            ),
            (
                $"SELECT challenge_id FROM {challenges} WHERE consumed_at IS NOT NULL AND consumed_at <= clock_timestamp() LIMIT 500 FOR UPDATE SKIP LOCKED",
                $"ix_{host.ChallengesTable}_consumed_at"
            ),
            (
                $"SELECT challenge_id FROM {challenges} WHERE revoked_at IS NOT NULL AND revoked_at <= clock_timestamp() LIMIT 500 FOR UPDATE SKIP LOCKED",
                $"ix_{host.ChallengesTable}_revoked_at"
            ),
        };

        foreach (var (sql, expectedIndex) in cases)
        {
#pragma warning disable CA2100 // Test-generated table names from Fixture.
            await using var cmd = new NpgsqlCommand($"EXPLAIN (FORMAT JSON) {sql};", connection);
#pragma warning restore CA2100
            var planJson = (string)(await cmd.ExecuteScalarAsync(AbortToken))!;
            planJson.Should().Contain(expectedIndex);
        }
    }
}
