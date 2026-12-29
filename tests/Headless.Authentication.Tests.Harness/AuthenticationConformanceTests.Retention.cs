// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Authentication;
using Headless.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

public abstract partial class AuthenticationConformanceTests<TFixture>
{
    [Fact]
    public async Task should_drain_expired_sessions_in_bounded_batches_and_preserve_active_and_within_window_revoked_sessions()
    {
        await using var host = await CreateHostAsync(configureSessions: s =>
        {
            s.StandardIdleLifetime = TimeSpan.FromMinutes(10);
            s.StandardAbsoluteLifetime = TimeSpan.FromMinutes(20);
            s.RevokedRetention = TimeSpan.FromHours(1);
            s.Retention.BatchSize = 2;
            s.Retention.MaxBatchesPerRun = 2;
        });

        await using var scope = host.Services.CreateAsyncScope();
        var sessions = scope.ServiceProvider.GetRequiredService<ISessionManager>();
        var purger = scope.ServiceProvider.GetRequiredService<IAuthenticationRetentionPurger>();

        // 5 sessions that will expire and age past RevokedRetention.
        var oldSessionIds = new List<Guid>();
        for (var i = 0; i < 5; i++)
        {
            var issued = await sessions.IssueAsync(
                new SessionIssueRequest
                {
                    Subject = new VerifiedSubject { SubjectId = $"old-user-{i}", Proofs = [] },
                },
                AbortToken
            );
            oldSessionIds.Add(issued.Session.SessionId);
        }

        // Advance 2h so old sessions are well past IdleLifetime (10m) + RevokedRetention (1h).
        await host.AdvanceAsync(TimeSpan.FromHours(2), AbortToken);

        // Issue a session whose IdleExpiresAt will age past cutoff, then revoke it so RevokedAt stays INSIDE RevokedRetention.
        var revokedGuarded = await sessions.IssueAsync(
            new SessionIssueRequest
            {
                Subject = new VerifiedSubject { SubjectId = "revoked-guarded", Proofs = [] },
            },
            AbortToken
        );
        await host.AdvanceAsync(TimeSpan.FromMinutes(50), AbortToken);
        (
            await sessions.RevokeAsync(
                revokedGuarded.Session.SessionId,
                SessionRevocationReason.AdminRevoked,
                cancellationToken: AbortToken
            )
        )
            .Should()
            .BeTrue();
        await host.AdvanceAsync(TimeSpan.FromMinutes(30), AbortToken);

        // Fresh active session.
        var active = await sessions.IssueAsync(
            new SessionIssueRequest
            {
                Subject = new VerifiedSubject { SubjectId = "active-user", Proofs = [] },
            },
            AbortToken
        );

        // On relational stores, skew app clock +30d ahead to prove DB clock governs purge cutoff.
        if (!string.Equals(Fixture.GetType().Name, "InMemoryAuthenticationFixture", StringComparison.Ordinal))
        {
            host.TimeProvider.Advance(TimeSpan.FromDays(30));
        }

        // Pass 1: BatchSize=2, MaxBatchesPerRun=2 -> deletes 4 of 5 old sessions.
        var pass1 = await purger.PurgeSessionsAsync(AbortToken);
        pass1.DeletedCount.Should().Be(4);
        pass1.BatchesExecuted.Should().Be(2);
        pass1.HasMore.Should().BeTrue();

        // Pass 2: deletes remaining 1 old session.
        var pass2 = await purger.PurgeSessionsAsync(AbortToken);
        pass2.DeletedCount.Should().Be(1);
        pass2.BatchesExecuted.Should().Be(1);
        pass2.HasMore.Should().BeFalse();

        foreach (var id in oldSessionIds)
        {
            (await sessions.GetAsync(id, AbortToken)).Should().BeNull();
        }

        // Revoked session whose IdleExpiresAt is 70m old but RevokedAt is only 30m old (< 1h RevokedRetention) MUST survive.
        (await sessions.GetAsync(revokedGuarded.Session.SessionId, AbortToken)).Should().NotBeNull();
        // Active session MUST survive.
        (await sessions.GetAsync(active.Session.SessionId, AbortToken)).Should().NotBeNull();
    }

    [Fact]
    public async Task should_drain_expired_challenges_in_bounded_batches_and_preserve_active_recently_revoked_and_totp_replay_markers()
    {
        await using var host = await CreateHostAsync(configureChallenges: c =>
        {
            c.DefaultTimeToLive = TimeSpan.FromMinutes(10);
            c.ConsumedRetention = TimeSpan.FromHours(1);
            c.Retention.BatchSize = 2;
            c.Retention.MaxBatchesPerRun = 2;
        });

        await using var scope = host.Services.CreateAsyncScope();
        var challenges = scope.ServiceProvider.GetRequiredService<IChallengeService>();
        var challengeStore = scope.ServiceProvider.GetRequiredService<IChallengeStore>();
        var purger = scope.ServiceProvider.GetRequiredService<IAuthenticationRetentionPurger>();
        var runner = host.Services.GetRequiredService<IRetentionRunner>();

        var targets = await runner.ListTargetsAsync(AbortToken);
        targets.Select(static t => t.Name).Should().Contain(["authentication.sessions", "authentication.challenges"]);

        // 5 challenges that will expire and age past ConsumedRetention.
        var oldIds = new List<Guid>();
        for (var i = 0; i < 5; i++)
        {
            var issued = await challenges.IssueAsync(
                new ChallengeIssueRequest { Purpose = "email_verify", Target = $"old-{i}@example.com" },
                AbortToken
            );
            oldIds.Add(issued.ChallengeId);
        }

        await host.AdvanceAsync(TimeSpan.FromHours(2), AbortToken);

        // Issue a challenge, advance 40m so ExpiresAt is 30m past, revoke it, then advance 40m so ExpiresAt is 70m past
        // (> 1h cutoff) while RevokedAt is only 40m old (< 1h ConsumedRetention).
        var revokedGuarded = await challenges.IssueAsync(
            new ChallengeIssueRequest { Purpose = "email_verify", Target = "revoked-guarded@example.com" },
            AbortToken
        );
        await host.AdvanceAsync(TimeSpan.FromMinutes(40), AbortToken);
        await challenges.RevokeByTargetAsync(
            "email_verify",
            "revoked-guarded@example.com",
            cancellationToken: AbortToken
        );
        await host.AdvanceAsync(TimeSpan.FromMinutes(40), AbortToken);

        // Active challenge + active TOTP replay marker.
        var active = await challenges.IssueAsync(
            new ChallengeIssueRequest { Purpose = "email_verify", Target = "active@example.com" },
            AbortToken
        );

        var replayMarkerId = Guid.CreateVersion7();
        var replayTarget = $"totp-user-{Guid.NewGuid():N}";
        (
            await challengeStore.TryAcquireReplayMarkerAsync(
                replayMarkerId,
                "totp_replay",
                replayTarget,
                subjectId: "totp-sub",
                TimeSpan.FromHours(2),
                AbortToken
            )
        )
            .Should()
            .BeTrue();

        // On relational stores, skew app clock +30d ahead to prove DB clock governs purge cutoff.
        if (!string.Equals(Fixture.GetType().Name, "InMemoryAuthenticationFixture", StringComparison.Ordinal))
        {
            host.TimeProvider.Advance(TimeSpan.FromDays(30));
        }

        // Pass 1: BatchSize=2, MaxBatchesPerRun=2 -> deletes 4 of 5 old challenges.
        var pass1 = await purger.PurgeChallengesAsync(AbortToken);
        pass1.DeletedCount.Should().Be(4);
        pass1.BatchesExecuted.Should().Be(2);
        pass1.HasMore.Should().BeTrue();

        // Pass 2: deletes remaining 1 old challenge.
        var pass2 = await purger.PurgeChallengesAsync(AbortToken);
        pass2.DeletedCount.Should().Be(1);
        pass2.BatchesExecuted.Should().Be(1);
        pass2.HasMore.Should().BeFalse();

        foreach (var id in oldIds)
        {
            (await challengeStore.GetAsync(id, AbortToken)).Should().BeNull();
        }

        (await challengeStore.GetAsync(revokedGuarded.ChallengeId, AbortToken)).Should().NotBeNull();
        (await challengeStore.GetAsync(active.ChallengeId, AbortToken)).Should().NotBeNull();

        // Active TOTP replay marker MUST survive purge (acquiring same marker again returns false).
        (
            await challengeStore.TryAcquireReplayMarkerAsync(
                replayMarkerId,
                "totp_replay",
                replayTarget,
                subjectId: "totp-sub",
                TimeSpan.FromHours(2),
                AbortToken
            )
        )
            .Should()
            .BeFalse();
    }
}
