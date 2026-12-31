// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using Headless.Authentication;
using Headless.Authentication.SqlServer;
using Headless.Hosting;
using Headless.Hosting.Schema;
using Headless.Sql;
using Headless.Sql.SqlServer;
using Headless.UnitOfWork;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Tests;

[Collection<SqlServerAuthenticationFixture>]
public sealed class SqlServerAuthenticationConformanceTests(SqlServerAuthenticationFixture fixture)
    : AuthenticationConformanceTests<SqlServerAuthenticationFixture>(fixture)
{
    [Fact]
    public async Task should_provision_and_verify_schema_idempotently()
    {
        await using var host = await CreateHostAsync();
        var runner = new SchemaRunner(host.Services.GetServices<SchemaContribution>());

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
            auth.UseSqlServer(options =>
                {
                    options.ConnectionString = Fixture.ConnectionString;
                    options.ChallengesTableName = $"ChUp_{suffix}";
                    options.SessionsTableName = $"SeUp_{suffix}";
                    options.AuthenticatorsTableName = $"AuUp_{suffix}";
                    options.RecoveryCodesTableName = $"RcUp_{suffix}";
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
                        SqlServerAuthenticationSchemaContribution.ChallengeSubjectStampStepVersion,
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
            auth.UseSqlServer(options =>
                {
                    options.ConnectionString = Fixture.ConnectionString;
                    options.ChallengesTableName = $"ChSi_{suffix}";
                    options.SessionsTableName = $"SeSi_{suffix}";
                    options.AuthenticatorsTableName = $"AuSi_{suffix}";
                    options.RecoveryCodesTableName = $"RcSi_{suffix}";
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
                        SqlServerAuthenticationSchemaContribution.ChallengeSubjectIdIndexStepVersion,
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
        var tooLongRecovery = new string('r', 47);
        var invalidServices = new ServiceCollection();
        invalidServices.AddHeadlessAuthentication(auth =>
            auth.UseSqlServer(options =>
            {
                options.ConnectionString = Fixture.ConnectionString;
                options.RecoveryCodesTableName = tooLongRecovery;
            })
        );
        await using var invalidProvider = invalidServices.BuildServiceProvider();
        var invalidOptions = invalidProvider.GetRequiredService<IOptions<SqlServerAuthenticationOptions>>();

        invalidOptions
            .Invoking(x => x.Value)
            .Should()
            .Throw<OptionsValidationException>()
            .WithMessage($"*63 bytes*fk_{tooLongRecovery}_authenticator*");

        var combinedOverflowServices = new ServiceCollection();
        combinedOverflowServices.AddHeadlessAuthentication(auth =>
            auth.UseSqlServer(options =>
            {
                options.ConnectionString = Fixture.ConnectionString;
                options.ChallengesTableName = new string('C', 44);
                options.SessionsTableName = new string('S', 40);
                options.AuthenticatorsTableName = new string('A', 60);
                options.RecoveryCodesTableName = new string('R', 46);
            })
        );
        await using var combinedOverflowProvider = combinedOverflowServices.BuildServiceProvider();
        combinedOverflowProvider
            .GetRequiredService<IOptions<SqlServerAuthenticationOptions>>()
            .Invoking(x => x.Value)
            .Should()
            .Throw<OptionsValidationException>()
            .WithMessage("*200-character*");

        var suffix = Guid.NewGuid().ToString("N")[..8];
        var maxChallenges = $"C_{new string('x', 34)}{suffix}"; // 44 chars
        var maxSessions = $"S_{new string('x', 30)}{suffix}"; // 40 chars
        var maxAuthenticators = $"A_{new string('x', 50)}{suffix}"; // 60 chars
        var maxRecoveryCodes = $"R_{new string('x', 36)}{suffix}"; // 46 chars

        await _ProvisionAndVerifyAsync(
            challengesTable: maxChallenges,
            sessionsTable: maxSessions,
            authenticatorsTable: $"Au1_{suffix}",
            recoveryCodesTable: $"Rc1_{suffix}"
        );
        await _ProvisionAndVerifyAsync(
            challengesTable: $"Ch2_{suffix}",
            sessionsTable: $"Se2_{suffix}",
            authenticatorsTable: maxAuthenticators,
            recoveryCodesTable: maxRecoveryCodes
        );

        await using var connection = new SqlConnection(Fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);

        var expectedObjects = new[]
        {
            $"IX_{maxChallenges}_ExpiredRetention",
            $"IX_{maxSessions}_AbsoluteExpiresAt",
            $"PK_{maxAuthenticators}",
            $"FK_{maxRecoveryCodes}_Authenticator",
        };
        await using var cmd = new SqlCommand(
            """
            SELECT i.name
            FROM sys.indexes i
            JOIN sys.objects o ON o.object_id = i.object_id
            JOIN sys.schemas s ON s.schema_id = o.schema_id
            WHERE s.name = N'headless' AND i.name IN (@N0, @N1)
            UNION ALL
            SELECT kc.name
            FROM sys.key_constraints kc
            JOIN sys.schemas s ON s.schema_id = kc.schema_id
            WHERE s.name = N'headless' AND kc.name = @N2
            UNION ALL
            SELECT fk.name
            FROM sys.foreign_keys fk
            JOIN sys.schemas s ON s.schema_id = fk.schema_id
            WHERE s.name = N'headless' AND fk.name = @N3;
            """,
            connection
        );
        cmd.Parameters.AddWithValue("@N0", expectedObjects[0]);
        cmd.Parameters.AddWithValue("@N1", expectedObjects[1]);
        cmd.Parameters.AddWithValue("@N2", expectedObjects[2]);
        cmd.Parameters.AddWithValue("@N3", expectedObjects[3]);

        var foundObjects = new List<string>();
        await using (var reader = await cmd.ExecuteReaderAsync(AbortToken))
        {
            while (await reader.ReadAsync(AbortToken))
            {
                foundObjects.Add(reader.GetString(0));
            }
        }

        foundObjects.Should().BeEquivalentTo(expectedObjects);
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
            auth.UseSqlServer(options =>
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
    public async Task should_seek_timestamp_indexes_for_all_session_and_challenge_retention_arms()
    {
        await using var host = await CreateHostAsync();
        var sessionStore = (RelationalSessionStore)host.Services.GetRequiredService<ISessionStore>();
        var challengeStore = (RelationalChallengeStore)host.Services.GetRequiredService<IChallengeStore>();
        var dialect = SqlServerDialect.Instance;

        await using var connection = new SqlConnection(Fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);

        var cases = new (string Sql, TimeSpan Retention, string ExpectedIndex)[]
        {
            (sessionStore.PurgeIdleExpiredSql, TimeSpan.FromDays(7), $"IX_{host.SessionsTable}_IdleRetention"),
            (sessionStore.PurgeAbsoluteExpiredSql, TimeSpan.FromDays(7), $"IX_{host.SessionsTable}_AbsoluteRetention"),
            (sessionStore.PurgeRevokedSql, TimeSpan.FromDays(7), $"IX_{host.SessionsTable}_RevokedAt"),
            (challengeStore.PurgeExpiredSql, TimeSpan.Zero, $"IX_{host.ChallengesTable}_ExpiredRetention"),
            (challengeStore.PurgeConsumedSql, TimeSpan.Zero, $"IX_{host.ChallengesTable}_ConsumedAt"),
            (challengeStore.PurgeRevokedSql, TimeSpan.Zero, $"IX_{host.ChallengesTable}_RevokedAt"),
        };

        // Prior tests using Serializable transactions can leave a pooled SQL Server connection at Serializable,
        // where READPAST in the retention DELETE statements is rejected; reset to READ COMMITTED explicitly.
        await using (
            var xmlOn = new SqlCommand(
                "SET TRANSACTION ISOLATION LEVEL READ COMMITTED; SET STATISTICS XML ON;",
                connection
            )
        )
        {
            await xmlOn.ExecuteNonQueryAsync(AbortToken);
        }

        try
        {
            foreach (var (sql, retention, expectedIndex) in cases)
            {
#pragma warning disable CA2100 // Store-rendered SQL with validated identifiers.
                await using var cmd = new SqlCommand(sql, connection);
#pragma warning restore CA2100
                dialect.AddDuration(cmd, "Retention", retention);
                dialect.AddParameter(cmd, "BatchSize", SqlColumnType.Int32, 500);

                string? planXml = null;
                await using var reader = await cmd.ExecuteReaderAsync(AbortToken);
                do
                {
                    while (await reader.ReadAsync(AbortToken))
                    {
                        if (
                            reader.FieldCount == 1
                            && reader.GetValue(0) is string xml
                            && xml.Contains("ShowPlanXML", StringComparison.Ordinal)
                        )
                        {
                            planXml = xml;
                        }
                    }
                } while (await reader.NextResultAsync(AbortToken));

                planXml.Should().NotBeNull();
                planXml.Should().Contain(expectedIndex).And.Contain("Index Seek");
            }
        }
        finally
        {
            await using var xmlOff = new SqlCommand("SET STATISTICS XML OFF;", connection);
            await xmlOff.ExecuteNonQueryAsync(CancellationToken.None);
        }
    }

    [Theory]
    [InlineData(IsolationLevel.RepeatableRead, false)]
    [InlineData(IsolationLevel.RepeatableRead, true)]
    [InlineData(IsolationLevel.Serializable, false)]
    [InlineData(IsolationLevel.Serializable, true)]
    public async Task should_not_hold_the_session_while_the_refresh_guard_runs(
        IsolationLevel isolation,
        bool presentPreviousToken
    )
    {
        await using var host = await CreateHostAsync(configureSessions: s => s.GraceWindow = TimeSpan.FromMinutes(5));
        await using var services = host.Services.CreateAsyncScope();
        var sessions = services.ServiceProvider.GetRequiredService<ISessionManager>();
        var factory = host.Services.GetRequiredService<IUnitOfWorkFactory>();
        var subject = new VerifiedSubject { SubjectId = "guard-lock-user", Proofs = [] };
        var issued = await sessions.IssueAsync(new SessionIssueRequest { Subject = subject }, AbortToken);
        var request = new SessionRefreshRequest { RefreshToken = issued.RefreshToken };

        if (presentPreviousToken)
        {
            // The token is then one generation old, so the refresh also reads the grace window before the guard.
            (await sessions.RefreshAsync(request, AbortToken)).Succeeded.Should().BeTrue();
        }

        await using var connection = new SqlConnection(Fixture.ConnectionString);
        await using var unit = await factory.BeginAsync(connection, isolation, AbortToken);
        var guardRan = false;
        var refreshed = await unit.Sessions.RefreshAsync(
            request,
            async (context, ct) =>
            {
                // A suspension that revokes the session here must not wait for this unit, which is waiting for its guard.
                await using var other = new SqlConnection(Fixture.ConnectionString);
                await other.OpenAsync(ct);

                // A blocked statement fails at once with error 1222 instead of waiting.
                await using (var command = new SqlCommand("SET LOCK_TIMEOUT 0;", other))
                {
                    await command.ExecuteNonQueryAsync(ct);
                }

                await using var suspension = await factory.BeginAsync(other, ct);
                var revoked = await suspension.Sessions.RevokeAsync(
                    context.Session.SessionId,
                    SessionRevocationReason.AdminRevoked,
                    cancellationToken: ct
                );
                revoked.Should().BeTrue();
                await suspension.CompleteAsync(ct);
                guardRan = true;

                return SessionRefreshValidationResult.Allow();
            },
            AbortToken
        );

        guardRan.Should().BeTrue();
        refreshed.FailureReason.Should().Be(SessionRefreshFailureReason.Revoked);
    }

    [Theory]
    [InlineData(IsolationLevel.RepeatableRead)]
    [InlineData(IsolationLevel.Serializable)]
    public async Task should_lock_an_authenticator_when_a_unit_reads_it(IsolationLevel isolation)
    {
        await using var host = await CreateHostAsync();
        await using var services = host.Services.CreateAsyncScope();
        const string subjectId = "totp-unit-read-lock";
        await services
            .ServiceProvider.GetRequiredService<ITotpService>()
            .BeginSetupAsync(
                new TotpSetupRequest { SubjectId = subjectId, AccountLabel = "unit@example.com" },
                AbortToken
            );
        var store = (IEnlistableTotpStore)host.Services.GetRequiredService<ITotpStore>();
        var factory = host.Services.GetRequiredService<IUnitOfWorkFactory>();
        await using var first = await _EnlistAsync(factory, isolation);
        await using var second = await _EnlistAsync(factory, isolation);

        (await store.GetEnlistedAsync(first.Unit, subjectId, AbortToken)).Should().NotBeNull();

        // Two shared locks would let both reads through, and the writes that follow would deadlock.
        var read = () => store.GetEnlistedAsync(second.Unit, subjectId, AbortToken);
        (await read.Should().ThrowAsync<SqlException>()).Which.Number.Should().Be(1222);
    }

    private async Task<TestUnit> _EnlistAsync(IUnitOfWorkFactory factory, IsolationLevel isolation)
    {
        var connection = new SqlConnection(Fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);

        // A blocked statement fails at once with error 1222 instead of waiting.
        await using (var command = new SqlCommand("SET LOCK_TIMEOUT 0;", connection))
        {
            await command.ExecuteNonQueryAsync(AbortToken);
        }

        var transaction = (SqlTransaction)await connection.BeginTransactionAsync(isolation, AbortToken);

        return new TestUnit(factory.Enlist(connection, transaction), connection, transaction);
    }
}
