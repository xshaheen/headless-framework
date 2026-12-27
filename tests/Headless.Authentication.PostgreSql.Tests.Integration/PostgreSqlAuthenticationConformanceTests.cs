// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Authentication;
using Headless.Hosting.Schema;
using Headless.Sql;
using Headless.Sql.PostgreSql;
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
        var sessionStore = (RelationalSessionStore)host.Services.GetRequiredService<ISessionStore>();
        var challengeStore = (RelationalChallengeStore)host.Services.GetRequiredService<IChallengeStore>();
        var dialect = PostgreSqlDialect.Instance;

        await using var connection = new NpgsqlConnection(Fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);

        await using (var off = new NpgsqlCommand("SET enable_seqscan = off;", connection))
        {
            await off.ExecuteNonQueryAsync(AbortToken);
        }

        var cases = new (string Sql, TimeSpan Retention, string[] ExpectedIndexes)[]
        {
            (
                sessionStore.PurgeIdleExpiredSql,
                TimeSpan.FromDays(7),
                [$"ix_{host.SessionsTable}_idle_ret", $"ix_{host.SessionsTable}_idle_expires_at"]
            ),
            (
                sessionStore.PurgeAbsoluteExpiredSql,
                TimeSpan.FromDays(7),
                [$"ix_{host.SessionsTable}_abs_ret", $"ix_{host.SessionsTable}_absolute_expires_at"]
            ),
            (sessionStore.PurgeRevokedSql, TimeSpan.FromDays(7), [$"ix_{host.SessionsTable}_revoked_at"]),
            (
                challengeStore.PurgeExpiredSql,
                TimeSpan.Zero,
                [$"ix_{host.ChallengesTable}_exp_ret", $"ix_{host.ChallengesTable}_expires_at"]
            ),
            (challengeStore.PurgeConsumedSql, TimeSpan.Zero, [$"ix_{host.ChallengesTable}_consumed_at"]),
            (challengeStore.PurgeRevokedSql, TimeSpan.Zero, [$"ix_{host.ChallengesTable}_revoked_at"]),
        };

        foreach (var (sql, retention, expectedIndexes) in cases)
        {
#pragma warning disable CA2100 // Store-rendered SQL with validated identifiers.
            await using var cmd = new NpgsqlCommand($"EXPLAIN (FORMAT JSON) {sql}", connection);
#pragma warning restore CA2100
            dialect.AddDuration(cmd, "Retention", retention);
            dialect.AddParameter(cmd, "BatchSize", SqlColumnType.Int32, 500);
            var planJson = (string)(await cmd.ExecuteScalarAsync(AbortToken))!;
            planJson.Should().Contain("Index");
            expectedIndexes.Should().Contain(idx => planJson.Contains(idx, StringComparison.Ordinal));
        }
    }
}
