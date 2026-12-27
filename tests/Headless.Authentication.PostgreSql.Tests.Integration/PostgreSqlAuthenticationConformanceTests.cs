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

        // Seed representative active rows and ANALYZE so PostgreSQL plans against realistic table statistics rather
        // than an empty 0-row table where arbitrary partial indexes tie on cost with a Join Filter.
        var sessions = dialect.Qualify("headless", host.SessionsTable);
        var challenges = dialect.Qualify("headless", host.ChallengesTable);
        var seedSql = $"""
            INSERT INTO {sessions} (
                session_id, realm, subject_id, lifetime_class, allow_refresh, session_salt, key_id,
                generation, created_at, idle_expires_at, absolute_expires_at, revoked_at, factor_proofs_json
            )
            SELECT
                gen_random_uuid(), 'default', 'user-' || g, 0, true, E'\\x01020304', 'k1',
                1, now(), now() + interval '30 days', now() + interval '60 days',
                CASE WHEN g % 4 = 0 THEN now() ELSE NULL END, '[]'
            FROM generate_series(1, 200) AS g;

            INSERT INTO {challenges} (
                challenge_id, purpose, target, secret_hash, key_id, attempts, max_attempts,
                created_at, expires_at, consumed_at, revoked_at
            )
            SELECT
                gen_random_uuid(), 'login', 'user-' || g, E'\\x01020304', 'k1', 0, 5,
                now(), now() + interval '30 days',
                CASE WHEN g % 4 = 0 THEN now() ELSE NULL END,
                CASE WHEN g % 4 = 1 THEN now() ELSE NULL END
            FROM generate_series(1, 200) AS g;

            ANALYZE {sessions};
            ANALYZE {challenges};
            """;

#pragma warning disable CA2100 // Test-generated table names from fixture.
        await using (var seed = new NpgsqlCommand(seedSql, connection))
#pragma warning restore CA2100
        {
            await seed.ExecuteNonQueryAsync(AbortToken);
        }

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
