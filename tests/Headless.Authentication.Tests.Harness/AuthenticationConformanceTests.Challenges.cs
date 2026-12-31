// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Authentication;
using Headless.UnitOfWork;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

// Listing, and verifying inside a caller's unit of work. Relational engines hold row locks until the unit ends, so these
// tests read what a unit wrote only after it ended.
public abstract partial class AuthenticationConformanceTests<TFixture>
{
    private const string _Invite = "invite";

    [Fact]
    public async Task should_list_only_the_verifiable_challenges_of_the_named_subjects_newest_first()
    {
        await using var host = await CreateHostAsync();
        var challenges = host.Services.GetRequiredService<IChallengeService>();

        var first = await _IssueInOrderAsync(host, challenges, _MakeInvite("a1@example.com", "s1"), AbortToken);
        var second = await _IssueInOrderAsync(host, challenges, _MakeInvite("a2@example.com", "s1"), AbortToken);
        var other = await _IssueInOrderAsync(host, challenges, _MakeInvite("b1@example.com", "s2"), AbortToken);
        await _IssueInOrderAsync(host, challenges, _MakeInvite("c1@example.com", "s3"), AbortToken);
        await _IssueInOrderAsync(
            host,
            challenges,
            _MakeInvite("a3@example.com", "s1") with
            {
                Purpose = "other",
            },
            AbortToken
        );
        var revoked = await _IssueInOrderAsync(host, challenges, _MakeInvite("a4@example.com", "s1"), AbortToken);
        await challenges.RevokeByTargetAsync(_Invite, "a4@example.com", cancellationToken: AbortToken);
        var consumed = await _IssueInOrderAsync(host, challenges, _MakeInvite("b2@example.com", "s2"), AbortToken);
        (await _VerifyInviteAsync(challenges, consumed.ChallengeId, consumed.Secret)).Succeeded.Should().BeTrue();
        var exhausted = await _IssueInOrderAsync(
            host,
            challenges,
            _MakeInvite("b3@example.com", "s2") with
            {
                MaxAttempts = 1,
            },
            AbortToken
        );
        (await _VerifyInviteAsync(challenges, exhausted.ChallengeId, _WrongCode(exhausted.Secret)))
            .FailureReason.Should()
            .Be(ChallengeVerifyFailureReason.InvalidSecret);

        var active = await challenges.ListForSubjectsAsync(
            new ChallengeListQuery { Purpose = _Invite, SubjectIds = ["s1", "s2"] },
            AbortToken
        );

        active.TotalCount.Should().Be(3);
        active
            .Items.Select(x => x.ChallengeId)
            .Should()
            .Equal(other.ChallengeId, second.ChallengeId, first.ChallengeId);
        active.Items[0].SubjectId.Should().Be("s2");
        active.Items[0].Target.Should().Be("b1@example.com");

        var all = await challenges.ListForSubjectsAsync(
            new ChallengeListQuery
            {
                Purpose = _Invite,
                SubjectIds = ["s1", "s2"],
                IncludeEnded = true,
            },
            AbortToken
        );

        all.TotalCount.Should().Be(6);
        all.Items.Select(x => x.ChallengeId)
            .Should()
            .Equal(
                exhausted.ChallengeId,
                consumed.ChallengeId,
                revoked.ChallengeId,
                other.ChallengeId,
                second.ChallengeId,
                first.ChallengeId
            );
        all.Items.Single(x => x.ChallengeId == revoked.ChallengeId).RevokedAt.Should().NotBeNull();
        all.Items.Single(x => x.ChallengeId == consumed.ChallengeId).ConsumedAt.Should().NotBeNull();
        all.Items.Single(x => x.ChallengeId == exhausted.ChallengeId).Attempts.Should().Be(1);
    }

    [Fact]
    public async Task should_list_challenges_by_tenant_one_page_at_a_time()
    {
        await using var host = await CreateHostAsync();
        var challenges = host.Services.GetRequiredService<IChallengeService>();
        var t1Old = await _IssueInOrderAsync(
            host,
            challenges,
            _MakeInvite("x1@example.com", "s1") with
            {
                TenantId = "t1",
            },
            AbortToken
        );
        var t2 = await _IssueInOrderAsync(
            host,
            challenges,
            _MakeInvite("x2@example.com", "s1") with
            {
                TenantId = "t2",
            },
            AbortToken
        );
        var t1New = await _IssueInOrderAsync(
            host,
            challenges,
            _MakeInvite("x3@example.com", "s1") with
            {
                TenantId = "t1",
            },
            AbortToken
        );

        var firstPage = await challenges.ListForSubjectsAsync(
            new ChallengeListQuery
            {
                Purpose = _Invite,
                SubjectIds = ["s1"],
                TenantId = "t1",
                Limit = 1,
            },
            AbortToken
        );
        var secondPage = await challenges.ListForSubjectsAsync(
            new ChallengeListQuery
            {
                Purpose = _Invite,
                SubjectIds = ["s1"],
                TenantId = "t1",
                Offset = 1,
                Limit = 1,
            },
            AbortToken
        );
        var pastTheEnd = await challenges.ListForSubjectsAsync(
            new ChallengeListQuery
            {
                Purpose = _Invite,
                SubjectIds = ["s1"],
                TenantId = "t1",
                Offset = 2,
            },
            AbortToken
        );
        var everyTenant = await challenges.ListForSubjectsAsync(
            new ChallengeListQuery { Purpose = _Invite, SubjectIds = ["s1"] },
            AbortToken
        );

        firstPage.TotalCount.Should().Be(2);
        firstPage.Items.Select(x => x.ChallengeId).Should().Equal(t1New.ChallengeId);
        secondPage.Items.Select(x => x.ChallengeId).Should().Equal(t1Old.ChallengeId);
        pastTheEnd.TotalCount.Should().Be(2);
        pastTheEnd.Items.Should().BeEmpty();
        everyTenant
            .Items.Select(x => x.ChallengeId)
            .Should()
            .Equal(t1New.ChallengeId, t2.ChallengeId, t1Old.ChallengeId);
    }

    [Fact]
    public async Task should_leave_an_expired_challenge_out_of_the_list_unless_ended_ones_are_asked_for()
    {
        await using var host = await CreateHostAsync();
        var challenges = host.Services.GetRequiredService<IChallengeService>();
        var issued = await challenges.IssueAsync(
            _MakeInvite("late@example.com", "s1") with
            {
                TimeToLive = TimeSpan.FromMinutes(5),
            },
            AbortToken
        );

        await host.AdvanceAsync(TimeSpan.FromMinutes(6), AbortToken);

        var active = await challenges.ListForSubjectsAsync(
            new ChallengeListQuery { Purpose = _Invite, SubjectIds = ["s1"] },
            AbortToken
        );
        var all = await challenges.ListForSubjectsAsync(
            new ChallengeListQuery
            {
                Purpose = _Invite,
                SubjectIds = ["s1"],
                IncludeEnded = true,
            },
            AbortToken
        );

        active.TotalCount.Should().Be(0);
        active.Items.Should().BeEmpty();
        all.Items.Select(x => x.ChallengeId).Should().Equal(issued.ChallengeId);
    }

    [Fact]
    public async Task should_refuse_an_invalid_list_query_before_reading()
    {
        await using var host = await CreateHostAsync();
        var challenges = host.Services.GetRequiredService<IChallengeService>();
        var valid = new ChallengeListQuery { Purpose = _Invite, SubjectIds = ["s1"] };

        var empty = () => challenges.ListForSubjectsAsync(valid with { SubjectIds = [] }, AbortToken);
        var repeated = () => challenges.ListForSubjectsAsync(valid with { SubjectIds = ["s1", "s1"] }, AbortToken);
        var tooMany = () =>
            challenges.ListForSubjectsAsync(
                valid with
                {
                    SubjectIds =
                    [
                        .. Enumerable.Range(0, ChallengeFieldLimits.ListSubjectIdsMaxCount + 1).Select(i => $"s{i}"),
                    ],
                },
                AbortToken
            );
        var blankSubject = () => challenges.ListForSubjectsAsync(valid with { SubjectIds = [" "] }, AbortToken);
        var negativeOffset = () => challenges.ListForSubjectsAsync(valid with { Offset = -1 }, AbortToken);
        var hugeLimit = () =>
            challenges.ListForSubjectsAsync(valid with { Limit = ChallengeFieldLimits.ListLimitMax + 1 }, AbortToken);

        await empty.Should().ThrowAsync<ArgumentException>();
        await repeated.Should().ThrowAsync<ArgumentException>();
        await tooMany.Should().ThrowAsync<ArgumentException>();
        await blankSubject.Should().ThrowAsync<ArgumentException>();
        await negativeOffset.Should().ThrowAsync<ArgumentOutOfRangeException>();
        await hugeLimit.Should().ThrowAsync<ArgumentOutOfRangeException>();
    }

    [Fact]
    public async Task should_consume_a_challenge_verified_in_a_unit_only_when_the_unit_commits()
    {
        await using var host = await CreateHostAsync();
        var challenges = host.Services.GetRequiredService<IChallengeService>();
        var store = host.Services.GetRequiredService<IChallengeStore>();
        var issued = await challenges.IssueAsync(_MakeOtp("consume@example.com"), AbortToken);
        var request = new ChallengeVerifyRequest
        {
            ChallengeId = issued.ChallengeId,
            Purpose = ChallengePurpose.SignInOtp,
            Secret = issued.Secret,
        };

        await _RunAsync(host, async unit =>
        {
            var verified = await unit.Challenges.VerifyAsync(request, AbortToken);
            verified.Succeeded.Should().BeTrue();
            verified.Challenge!.ConsumedAt.Should().NotBeNull();

            // The unit sees its own consumption.
            (await unit.Challenges.VerifyAsync(request, AbortToken))
                .FailureReason.Should()
                .Be(ChallengeVerifyFailureReason.AlreadyConsumed);
            await unit.RollbackAsync();
        });

        var afterRollback = (await store.GetAsync(issued.ChallengeId, AbortToken))!;
        afterRollback.ConsumedAt.Should().BeNull();
        afterRollback.Attempts.Should().Be(0);

        await _RunAsync(host, async unit =>
        {
            (await unit.Challenges.VerifyAsync(request, AbortToken)).Succeeded.Should().BeTrue();
        });

        (await store.GetAsync(issued.ChallengeId, AbortToken))!.ConsumedAt.Should().NotBeNull();
        (await challenges.VerifyAsync(request, AbortToken))
            .FailureReason.Should()
            .Be(ChallengeVerifyFailureReason.AlreadyConsumed);
    }

    [Fact]
    public async Task should_count_a_failed_attempt_in_a_unit_once_whether_the_unit_commits_or_rolls_back()
    {
        await using var host = await CreateHostAsync();
        var challenges = host.Services.GetRequiredService<IChallengeService>();
        var store = host.Services.GetRequiredService<IChallengeStore>();
        var issued = await challenges.IssueAsync(_MakeOtp("guess@example.com") with { MaxAttempts = 3 }, AbortToken);
        var wrong = new ChallengeVerifyRequest
        {
            ChallengeId = issued.ChallengeId,
            Purpose = ChallengePurpose.SignInOtp,
            Secret = _WrongCode(issued.Secret),
        };

        await _RunAsync(host, async unit =>
        {
            var failed = await unit.Challenges.VerifyAsync(wrong, AbortToken);
            failed.FailureReason.Should().Be(ChallengeVerifyFailureReason.InvalidSecret);
            failed.RemainingAttempts.Should().Be(2);
            await unit.RollbackAsync();
        });

        (await store.GetAsync(issued.ChallengeId, AbortToken))!.Attempts.Should().Be(1);

        await _RunAsync(host, async unit =>
        {
            (await unit.Challenges.VerifyAsync(wrong, AbortToken))
                .FailureReason.Should()
                .Be(ChallengeVerifyFailureReason.InvalidSecret);
        });

        (await store.GetAsync(issued.ChallengeId, AbortToken))!.Attempts.Should().Be(2);

        // A block that throws rolls back too, and the attempt still counts, up to the cap.
        var failing = () => _RunAsync(host, async unit =>
            {
                await unit.Challenges.VerifyAsync(wrong, AbortToken);
                throw new InvalidOperationException("caller failed");
            });
        await failing.Should().ThrowAsync<InvalidOperationException>().WithMessage("caller failed");

        var exhausted = (await store.GetAsync(issued.ChallengeId, AbortToken))!;
        exhausted.Attempts.Should().Be(3);
        (await challenges.VerifyAsync(wrong with { Secret = issued.Secret }, AbortToken))
            .FailureReason.Should()
            .Be(ChallengeVerifyFailureReason.MaxAttemptsExceeded);
    }

    [Fact]
    public async Task should_keep_a_subject_stamp_refusal_counted_when_the_unit_rolls_back()
    {
        await using var host = await CreateHostAsync();
        var challenges = host.Services.GetRequiredService<IChallengeService>();
        var store = host.Services.GetRequiredService<IChallengeStore>();
        var issued = await challenges.IssueAsync(
            _MakeOtp("stamp@example.com") with
            {
                SubjectStamp = "s1",
            },
            AbortToken
        );

        await _RunAsync(host, async unit =>
        {
            var refused = await unit.Challenges.VerifyAsync(
                new ChallengeVerifyRequest
                {
                    ChallengeId = issued.ChallengeId,
                    Purpose = ChallengePurpose.SignInOtp,
                    Secret = issued.Secret,
                    SubjectStamp = "s2",
                },
                AbortToken
            );
            refused.FailureReason.Should().Be(ChallengeVerifyFailureReason.SubjectStampChanged);
            await unit.RollbackAsync();
        });

        var stored = (await store.GetAsync(issued.ChallengeId, AbortToken))!;
        stored.Attempts.Should().Be(1);
        stored.ConsumedAt.Should().BeNull();
    }

    [Fact]
    public async Task should_verify_a_target_and_an_opaque_token_inside_a_unit()
    {
        await using var host = await CreateHostAsync();
        var challenges = host.Services.GetRequiredService<IChallengeService>();
        var store = host.Services.GetRequiredService<IChallengeStore>();
        var code = await challenges.IssueAsync(_MakeOtp("target@example.com"), AbortToken);
        var link = await challenges.IssueAsync(
            _MakeOtp("link@example.com") with
            {
                SecretKind = ChallengeSecretKind.OpaqueToken,
            },
            AbortToken
        );
        var byTarget = new ChallengeVerifyByTargetRequest
        {
            Purpose = ChallengePurpose.SignInOtp,
            Target = "target@example.com",
            Secret = _WrongCode(code.Secret),
        };

        await _RunAsync(host, async unit =>
        {
            (await unit.Challenges.VerifyByTargetAsync(byTarget, AbortToken))
                .FailureReason.Should()
                .Be(ChallengeVerifyFailureReason.InvalidSecret);
            (
                await unit.Challenges.VerifyOpaqueTokenAsync(
                    ChallengePurpose.SignInOtp,
                    link.Secret,
                    cancellationToken: AbortToken
                )
            )
                .Succeeded.Should()
                .BeTrue();
            await unit.RollbackAsync();
        });

        (await store.GetAsync(code.ChallengeId, AbortToken))!.Attempts.Should().Be(1);
        (await store.GetAsync(link.ChallengeId, AbortToken))!.ConsumedAt.Should().BeNull();

        await _RunAsync(host, async unit =>
        {
            (await unit.Challenges.VerifyByTargetAsync(byTarget with { Secret = code.Secret }, AbortToken))
                .Succeeded.Should()
                .BeTrue();
            (
                await unit.Challenges.VerifyOpaqueTokenAsync(
                    new ChallengeVerifyOpaqueTokenRequest { Purpose = ChallengePurpose.SignInOtp, Token = link.Secret },
                    AbortToken
                )
            )
                .Succeeded.Should()
                .BeTrue();
            (
                await unit.Challenges.VerifyOpaqueTokenAsync(
                    ChallengePurpose.SignInOtp,
                    "not-a-token",
                    cancellationToken: AbortToken
                )
            )
                .FailureReason.Should()
                .Be(ChallengeVerifyFailureReason.NotFound);
        });

        (await store.GetAsync(code.ChallengeId, AbortToken))!.ConsumedAt.Should().NotBeNull();
        (await store.GetAsync(link.ChallengeId, AbortToken))!.ConsumedAt.Should().NotBeNull();
    }

    // Relational stores stamp CreatedAt on the database clock, so issues a few milliseconds apart can tie, and the
    // id tie-break then follows each engine's own uniqueidentifier order. Moving the store clock on after each issue
    // gives every challenge its own instant on every provider.
    private static async Task<ChallengeIssued> _IssueInOrderAsync(
        TestHostScope host,
        IChallengeService challenges,
        ChallengeIssueRequest request,
        CancellationToken cancellationToken
    )
    {
        var issued = await challenges.IssueAsync(request, cancellationToken);
        await host.AdvanceAsync(TimeSpan.FromSeconds(1), cancellationToken);

        return issued;
    }

    private static ChallengeIssueRequest _MakeInvite(string target, string subjectId) =>
        new()
        {
            Purpose = _Invite,
            Target = target,
            SubjectId = subjectId,
            SecretKind = ChallengeSecretKind.NumericCode,
        };

    private static Task<ChallengeVerifyResult> _VerifyInviteAsync(
        IChallengeService challenges,
        Guid challengeId,
        string secret
    ) =>
        challenges.VerifyAsync(
            new ChallengeVerifyRequest
            {
                ChallengeId = challengeId,
                Purpose = _Invite,
                Secret = secret,
            },
            AbortToken
        );

    private static string _WrongCode(string secret) =>
        string.Equals(secret, "000000", StringComparison.Ordinal) ? "111111" : "000000";
}
