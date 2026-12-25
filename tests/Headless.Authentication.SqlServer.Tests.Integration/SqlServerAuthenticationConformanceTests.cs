// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using Headless.Authentication;
using Headless.Hosting.Schema;
using Headless.UnitOfWork;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;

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
