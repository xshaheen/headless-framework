// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Authentication;
using Headless.Authentication.PostgreSql;
using Headless.Hosting.Schema;
using Headless.Sql;
using Headless.Sql.PostgreSql;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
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
    public async Task should_add_subject_stamps_to_a_challenges_table_provisioned_before_them()
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessAuthentication(auth =>
            auth.UsePostgreSql(options =>
                {
                    options.ConnectionString = Fixture.ConnectionString;
                    options.ChallengesTableName = $"ch_up_{suffix}";
                    options.SessionsTableName = $"se_up_{suffix}";
                    options.AuthenticatorsTableName = $"au_up_{suffix}";
                    options.RecoveryCodesTableName = $"rc_up_{suffix}";
                })
                .AddChallenges(static options => options.Pepper = "upgrade-pepper-at-least-32-characters-long")
        );
        await using var provider = services.BuildServiceProvider();
        var current = provider.GetServices<SchemaContribution>().Single();
        var earlier = new SchemaContribution(
            current.Feature,
            current.Dialect,
            current.CreateConnection,
            current.Schema,
            [
                .. current.Steps.TakeWhile(static step =>
                    !string.Equals(
                        step.Version,
                        PostgreSqlAuthenticationSchemaContribution.ChallengeSubjectStampStepVersion,
                        StringComparison.Ordinal
                    )
                ),
            ]
        );
        await new SchemaRunner([earlier]).ApplyAsync(AbortToken);
        var runner = new SchemaRunner([current]);
        (await runner.VerifyAsync(AbortToken)).Should().NotBeEmpty();

        await runner.ApplyAsync(AbortToken);

        (await runner.VerifyAsync(AbortToken)).Should().BeEmpty();
        var challenges = provider.GetRequiredService<IChallengeService>();
        var issued = await challenges.IssueAsync(
            new ChallengeIssueRequest
            {
                Purpose = "phone_change",
                Target = "+15550000001",
                SubjectStamp = "s1",
            },
            AbortToken
        );
        var stale = new ChallengeVerifyRequest
        {
            ChallengeId = issued.ChallengeId,
            Purpose = "phone_change",
            Secret = issued.Secret,
            SubjectStamp = "s2",
        };
        (await challenges.VerifyAsync(stale, AbortToken))
            .FailureReason.Should()
            .Be(ChallengeVerifyFailureReason.SubjectStampChanged);
        (await challenges.VerifyAsync(stale with { SubjectStamp = "s1" }, AbortToken)).Succeeded.Should().BeTrue();
    }

    [Fact]
    public async Task should_add_subject_id_index_to_a_challenges_table_provisioned_before_it()
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessAuthentication(auth =>
            auth.UsePostgreSql(options =>
                {
                    options.ConnectionString = Fixture.ConnectionString;
                    options.ChallengesTableName = $"ch_si_{suffix}";
                    options.SessionsTableName = $"se_si_{suffix}";
                    options.AuthenticatorsTableName = $"au_si_{suffix}";
                    options.RecoveryCodesTableName = $"rc_si_{suffix}";
                })
                .AddChallenges(static options => options.Pepper = "upgrade-pepper-at-least-32-characters-long")
        );
        await using var provider = services.BuildServiceProvider();
        var current = provider.GetServices<SchemaContribution>().Single();
        var earlier = new SchemaContribution(
            current.Feature,
            current.Dialect,
            current.CreateConnection,
            current.Schema,
            [
                .. current.Steps.TakeWhile(static step =>
                    !string.Equals(
                        step.Version,
                        PostgreSqlAuthenticationSchemaContribution.ChallengeSubjectIdIndexStepVersion,
                        StringComparison.Ordinal
                    )
                ),
            ]
        );
        await new SchemaRunner([earlier]).ApplyAsync(AbortToken);
        var runner = new SchemaRunner([current]);
        (await runner.VerifyAsync(AbortToken)).Should().NotBeEmpty();

        await runner.ApplyAsync(AbortToken);

        (await runner.VerifyAsync(AbortToken)).Should().BeEmpty();
        var expectedIndexName = $"ix_ch_si_{suffix}_subject_id";
        await using (var connection = new NpgsqlConnection(Fixture.ConnectionString))
        {
            await connection.OpenAsync(AbortToken);
            await using var cmd = new NpgsqlCommand(
                "SELECT indexdef FROM pg_indexes WHERE schemaname = 'headless' AND tablename = @table AND indexname = @index;",
                connection
            );
            cmd.Parameters.AddWithValue("table", $"ch_si_{suffix}");
            cmd.Parameters.AddWithValue("index", expectedIndexName);
            var indexDef = (string?)await cmd.ExecuteScalarAsync(AbortToken);
            indexDef.Should().NotBeNull();
            indexDef.Should().Contain("subject_id IS NOT NULL");
        }

        var challenges = provider.GetRequiredService<IChallengeService>();
        await challenges.IssueAsync(
            new ChallengeIssueRequest
            {
                Purpose = "invitation",
                Target = "a@example.com",
                SubjectId = "user-1",
            },
            AbortToken
        );
        (await challenges.DeleteForSubjectsAsync(new ChallengeDeleteRequest { SubjectIds = ["user-1"] }, AbortToken))
            .Should()
            .Be(1);
    }

    [Fact]
    public async Task should_reject_over_limit_table_names_and_provision_max_length_table_names()
    {
        var tooLongSessions = new string('s', 41);
        var invalidServices = new ServiceCollection();
        invalidServices.AddHeadlessAuthentication(auth =>
            auth.UsePostgreSql(options =>
            {
                options.ConnectionString = Fixture.ConnectionString;
                options.SessionsTableName = tooLongSessions;
            })
        );
        await using var invalidProvider = invalidServices.BuildServiceProvider();
        var invalidOptions = invalidProvider.GetRequiredService<IOptions<PostgreSqlAuthenticationOptions>>();

        invalidOptions
            .Invoking(x => x.Value)
            .Should()
            .Throw<OptionsValidationException>()
            .WithMessage($"*63 bytes*ix_{tooLongSessions}_absolute_expires_at*");

        var combinedOverflowServices = new ServiceCollection();
        combinedOverflowServices.AddHeadlessAuthentication(auth =>
            auth.UsePostgreSql(options =>
            {
                options.ConnectionString = Fixture.ConnectionString;
                options.ChallengesTableName = new string('c', 44);
                options.SessionsTableName = new string('s', 40);
                options.AuthenticatorsTableName = new string('a', 60);
                options.RecoveryCodesTableName = new string('r', 46);
            })
        );
        await using var combinedOverflowProvider = combinedOverflowServices.BuildServiceProvider();
        combinedOverflowProvider
            .GetRequiredService<IOptions<PostgreSqlAuthenticationOptions>>()
            .Invoking(x => x.Value)
            .Should()
            .Throw<OptionsValidationException>()
            .WithMessage("*200-character*");

        var suffix = Guid.NewGuid().ToString("N")[..8];
        var maxChallenges = $"c_{new string('x', 34)}{suffix}"; // 44 bytes -> ix_ + 44 + _purpose_subject = 63
        var maxSessions = $"s_{new string('x', 30)}{suffix}"; // 40 bytes -> ix_ + 40 + _absolute_expires_at = 63
        var maxAuthenticators = $"a_{new string('x', 50)}{suffix}"; // 60 bytes -> pk_ + 60 = 63
        var maxRecoveryCodes = $"r_{new string('x', 36)}{suffix}"; // 46 bytes -> fk_ + 46 + _authenticator = 63

        // Provision in two pairs so each registration's combined SchemaContribution.FeatureId stays within
        // headless_schema_history's varchar(200) column while still proving all four exact 63-byte table bounds.
        await _ProvisionAndVerifyAsync(
            challengesTable: maxChallenges,
            sessionsTable: maxSessions,
            authenticatorsTable: $"au1_{suffix}",
            recoveryCodesTable: $"rc1_{suffix}"
        );
        await _ProvisionAndVerifyAsync(
            challengesTable: $"ch2_{suffix}",
            sessionsTable: $"se2_{suffix}",
            authenticatorsTable: maxAuthenticators,
            recoveryCodesTable: maxRecoveryCodes
        );

        await using var connection = new NpgsqlConnection(Fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);

        await using (
            var indexCmd = new NpgsqlCommand(
                "SELECT indexname FROM pg_indexes WHERE schemaname = 'headless' AND indexname = ANY(@Names);",
                connection
            )
        )
        {
            var expectedIndexes = new[]
            {
                $"ix_{maxChallenges}_purpose_subject",
                $"ix_{maxSessions}_absolute_expires_at",
            };
            indexCmd.Parameters.AddWithValue("Names", expectedIndexes);
            var found = new List<string>();
            await using var reader = await indexCmd.ExecuteReaderAsync(AbortToken);

            while (await reader.ReadAsync(AbortToken))
            {
                found.Add(reader.GetString(0));
            }

            found.Should().BeEquivalentTo(expectedIndexes);
        }

        await using var constraintCmd = new NpgsqlCommand(
            """
            SELECT c.conname
            FROM pg_constraint c
            JOIN pg_namespace n ON n.oid = c.connamespace
            WHERE n.nspname = 'headless' AND c.conname = ANY(@Names);
            """,
            connection
        );
        var expectedConstraints = new[] { $"pk_{maxAuthenticators}", $"fk_{maxRecoveryCodes}_authenticator" };
        constraintCmd.Parameters.AddWithValue("Names", expectedConstraints);
        var foundConstraints = new List<string>();
        await using (var reader = await constraintCmd.ExecuteReaderAsync(AbortToken))
        {
            while (await reader.ReadAsync(AbortToken))
            {
                foundConstraints.Add(reader.GetString(0));
            }
        }

        foundConstraints.Should().BeEquivalentTo(expectedConstraints);
    }

    private async Task _ProvisionAndVerifyAsync(
        string challengesTable,
        string sessionsTable,
        string authenticatorsTable,
        string recoveryCodesTable
    )
    {
        var services = new ServiceCollection();
        services.AddHeadlessAuthentication(auth =>
            auth.UsePostgreSql(options =>
            {
                options.ConnectionString = Fixture.ConnectionString;
                options.ChallengesTableName = challengesTable;
                options.SessionsTableName = sessionsTable;
                options.AuthenticatorsTableName = authenticatorsTable;
                options.RecoveryCodesTableName = recoveryCodesTable;
            })
        );
        await using var provider = services.BuildServiceProvider();
        var runner = new SchemaRunner(provider.GetServices<SchemaContribution>());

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
