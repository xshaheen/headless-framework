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

    [Fact]
    public async Task should_delete_a_subjects_challenges_across_every_state_and_honor_purpose_and_tenant_filters()
    {
        await using var host = await CreateHostAsync();
        var challenges = host.Services.GetRequiredService<IChallengeService>();
        var store = host.Services.GetRequiredService<IChallengeStore>();
        const string otherPurpose = "password_reset";

        // Subject 1 across two tenants, two purposes, and every state (live, consumed, revoked, expired, exhausted).
        var s1T1InviteLive = await challenges.IssueAsync(
            _MakeInvite("s1-t1-live@example.com", "s1") with
            {
                TenantId = "t1",
            },
            AbortToken
        );
        var s1T1InviteRevoked = await challenges.IssueAsync(
            _MakeInvite("s1-t1-revoked@example.com", "s1") with
            {
                TenantId = "t1",
            },
            AbortToken
        );
        await challenges.RevokeByTargetAsync(_Invite, "s1-t1-revoked@example.com", "t1", AbortToken);
        var s1T1InviteConsumed = await challenges.IssueAsync(
            _MakeInvite("s1-t1-consumed@example.com", "s1") with
            {
                TenantId = "t1",
            },
            AbortToken
        );
        (
            await challenges.VerifyAsync(
                new ChallengeVerifyRequest
                {
                    ChallengeId = s1T1InviteConsumed.ChallengeId,
                    Purpose = _Invite,
                    Secret = s1T1InviteConsumed.Secret,
                    TenantId = "t1",
                },
                AbortToken
            )
        )
            .Succeeded.Should()
            .BeTrue();
        var s1T1OtherLive = await challenges.IssueAsync(
            _MakeInvite("s1-t1-other@example.com", "s1") with
            {
                Purpose = otherPurpose,
                TenantId = "t1",
            },
            AbortToken
        );
        var s1T2InviteExpired = await challenges.IssueAsync(
            _MakeInvite("s1-t2-expired@example.com", "s1") with
            {
                TenantId = "t2",
                TimeToLive = TimeSpan.FromMinutes(1),
            },
            AbortToken
        );
        var s1T2OtherExhausted = await challenges.IssueAsync(
            _MakeInvite("s1-t2-exhausted@example.com", "s1") with
            {
                Purpose = otherPurpose,
                TenantId = "t2",
                MaxAttempts = 1,
            },
            AbortToken
        );
        (
            await challenges.VerifyAsync(
                new ChallengeVerifyRequest
                {
                    ChallengeId = s1T2OtherExhausted.ChallengeId,
                    Purpose = otherPurpose,
                    Secret = _WrongCode(s1T2OtherExhausted.Secret),
                    TenantId = "t2",
                },
                AbortToken
            )
        )
            .FailureReason.Should()
            .Be(ChallengeVerifyFailureReason.InvalidSecret);
        var s1NullTenantOther = await challenges.IssueAsync(
            _MakeInvite("s1-null-other@example.com", "s1") with
            {
                Purpose = otherPurpose,
            },
            AbortToken
        );

        // Subject 2 and a subjectless challenge must remain untouched when deleting s1.
        var s2T1Invite = await challenges.IssueAsync(
            _MakeInvite("s2-t1@example.com", "s2") with
            {
                TenantId = "t1",
            },
            AbortToken
        );
        var s2T2Other = await challenges.IssueAsync(
            _MakeInvite("s2-t2@example.com", "s2") with
            {
                Purpose = otherPurpose,
                TenantId = "t2",
            },
            AbortToken
        );
        var s3T1Invite = await challenges.IssueAsync(
            _MakeInvite("s3-t1@example.com", "s3") with
            {
                TenantId = "t1",
            },
            AbortToken
        );
        var subjectless = await challenges.IssueAsync(
            _MakeInvite("anon@example.com", "s1") with
            {
                SubjectId = null,
                TenantId = "t1",
            },
            AbortToken
        );

        await host.AdvanceAsync(TimeSpan.FromMinutes(2), AbortToken);

        // 1. Delete s1 scoped by purpose + tenant: removes live, revoked, and consumed rows in (invite, t1).
        var deletedPurposeTenant = await challenges.DeleteForSubjectsAsync(
            new ChallengeDeleteRequest
            {
                SubjectIds = ["s1"],
                Purpose = _Invite,
                TenantId = "t1",
            },
            AbortToken
        );
        deletedPurposeTenant.Should().Be(3);
        (await store.GetAsync(s1T1InviteLive.ChallengeId, AbortToken)).Should().BeNull();
        (await store.GetAsync(s1T1InviteRevoked.ChallengeId, AbortToken)).Should().BeNull();
        (await store.GetAsync(s1T1InviteConsumed.ChallengeId, AbortToken)).Should().BeNull();
        (await store.GetAsync(s1T1OtherLive.ChallengeId, AbortToken)).Should().NotBeNull();
        (await store.GetAsync(s1T2InviteExpired.ChallengeId, AbortToken)).Should().NotBeNull();
        (await store.GetAsync(subjectless.ChallengeId, AbortToken)).Should().NotBeNull();

        // 2. Delete s1 scoped by tenant only: removes remaining purpose in t1, leaves t2 and null-tenant alone.
        var deletedTenantOnly = await challenges.DeleteForSubjectsAsync(
            new ChallengeDeleteRequest { SubjectIds = ["s1"], TenantId = "t1" },
            AbortToken
        );
        deletedTenantOnly.Should().Be(1);
        (await store.GetAsync(s1T1OtherLive.ChallengeId, AbortToken)).Should().BeNull();
        (await store.GetAsync(s1T2InviteExpired.ChallengeId, AbortToken)).Should().NotBeNull();
        (await store.GetAsync(s1T2OtherExhausted.ChallengeId, AbortToken)).Should().NotBeNull();
        (await store.GetAsync(s1NullTenantOther.ChallengeId, AbortToken)).Should().NotBeNull();

        // 3. Delete s1 scoped by purpose only (null tenant matches every tenant): removes expired invite in t2.
        var deletedPurposeOnly = await challenges.DeleteForSubjectsAsync(
            new ChallengeDeleteRequest { SubjectIds = ["s1"], Purpose = _Invite },
            AbortToken
        );
        deletedPurposeOnly.Should().Be(1);
        (await store.GetAsync(s1T2InviteExpired.ChallengeId, AbortToken)).Should().BeNull();

        // 4. Unfiltered delete for s1: removes remaining challenges across every purpose and tenant (t2 + null tenant).
        var deletedUnfiltered = await challenges.DeleteForSubjectsAsync(
            new ChallengeDeleteRequest { SubjectIds = ["s1"] },
            AbortToken
        );
        deletedUnfiltered.Should().Be(2);

        (
            await challenges.ListForSubjectsAsync(
                new ChallengeListQuery
                {
                    Purpose = _Invite,
                    SubjectIds = ["s1"],
                    IncludeEnded = true,
                },
                AbortToken
            )
        )
            .TotalCount.Should()
            .Be(0);
        (
            await challenges.ListForSubjectsAsync(
                new ChallengeListQuery
                {
                    Purpose = otherPurpose,
                    SubjectIds = ["s1"],
                    IncludeEnded = true,
                },
                AbortToken
            )
        )
            .TotalCount.Should()
            .Be(0);

        // Subject 2, subject 3, and subjectless challenges are completely untouched.
        (
            await challenges.ListForSubjectsAsync(
                new ChallengeListQuery
                {
                    Purpose = _Invite,
                    SubjectIds = ["s2"],
                    IncludeEnded = true,
                },
                AbortToken
            )
        )
            .Items.Select(x => x.ChallengeId)
            .Should()
            .Equal(s2T1Invite.ChallengeId);
        (
            await challenges.ListForSubjectsAsync(
                new ChallengeListQuery
                {
                    Purpose = otherPurpose,
                    SubjectIds = ["s2"],
                    IncludeEnded = true,
                },
                AbortToken
            )
        )
            .Items.Select(x => x.ChallengeId)
            .Should()
            .Equal(s2T2Other.ChallengeId);
        (await store.GetAsync(subjectless.ChallengeId, AbortToken)).Should().NotBeNull();

        // 5. Multi-subject delete erases all named subjects across purposes and tenants in one call.
        var deletedBatch = await challenges.DeleteForSubjectsAsync(
            new ChallengeDeleteRequest { SubjectIds = ["s2", "s3"] },
            AbortToken
        );
        deletedBatch.Should().Be(3);
        (await store.GetAsync(s2T1Invite.ChallengeId, AbortToken)).Should().BeNull();
        (await store.GetAsync(s2T2Other.ChallengeId, AbortToken)).Should().BeNull();
        (await store.GetAsync(s3T1Invite.ChallengeId, AbortToken)).Should().BeNull();
        (await store.GetAsync(subjectless.ChallengeId, AbortToken)).Should().NotBeNull();
    }

    [Fact]
    public async Task should_refuse_an_invalid_delete_request_before_deleting()
    {
        await using var host = await CreateHostAsync();
        var challenges = host.Services.GetRequiredService<IChallengeService>();
        var store = host.Services.GetRequiredService<IChallengeStore>();
        var issued = await challenges.IssueAsync(_MakeInvite("keep@example.com", "s1"), AbortToken);
        var valid = new ChallengeDeleteRequest { SubjectIds = ["s1"] };

        var empty = () => challenges.DeleteForSubjectsAsync(valid with { SubjectIds = [] }, AbortToken);
        var repeated = () => challenges.DeleteForSubjectsAsync(valid with { SubjectIds = ["s1", "s1"] }, AbortToken);
        var tooMany = () =>
            challenges.DeleteForSubjectsAsync(
                valid with
                {
                    SubjectIds =
                    [
                        .. Enumerable.Range(0, ChallengeFieldLimits.DeleteSubjectIdsMaxCount + 1).Select(i => $"s{i}"),
                    ],
                },
                AbortToken
            );
        var blankSubject = () => challenges.DeleteForSubjectsAsync(valid with { SubjectIds = [" "] }, AbortToken);
        var blankPurpose = () => challenges.DeleteForSubjectsAsync(valid with { Purpose = " " }, AbortToken);
        var paddedTenant = () => challenges.DeleteForSubjectsAsync(valid with { TenantId = " t1 " }, AbortToken);

        await empty.Should().ThrowAsync<ArgumentException>();
        await repeated.Should().ThrowAsync<ArgumentException>();
        await tooMany.Should().ThrowAsync<ArgumentException>();
        await blankSubject.Should().ThrowAsync<ArgumentException>();
        await blankPurpose.Should().ThrowAsync<ArgumentException>();
        await paddedTenant.Should().ThrowAsync<ArgumentException>();
        (await store.GetAsync(issued.ChallengeId, AbortToken)).Should().NotBeNull();
    }

    [Fact]
    public async Task should_delete_challenges_in_a_unit_only_when_the_unit_commits()
    {
        await using var host = await CreateHostAsync();
        var challenges = host.Services.GetRequiredService<IChallengeService>();
        var store = host.Services.GetRequiredService<IChallengeStore>();
        const string otherPurpose = "password_reset";

        var s1Live = await challenges.IssueAsync(
            _MakeInvite("uow-live@example.com", "s1") with
            {
                TenantId = "t1",
            },
            AbortToken
        );
        var s1Revoked = await challenges.IssueAsync(
            _MakeInvite("uow-revoked@example.com", "s1") with
            {
                Purpose = otherPurpose,
                TenantId = "t2",
            },
            AbortToken
        );
        await challenges.RevokeByTargetAsync(otherPurpose, "uow-revoked@example.com", "t2", AbortToken);
        var s2Live = await challenges.IssueAsync(
            _MakeInvite("uow-s2@example.com", "s2") with
            {
                TenantId = "t1",
            },
            AbortToken
        );

        var deleteS1 = new ChallengeDeleteRequest { SubjectIds = ["s1"] };

        // A throwing RunAsync block rolls back the delete.
        var throwing = () => _RunAsync(host, async unit =>
            {
                (await unit.Challenges.DeleteForSubjectsAsync(deleteS1, AbortToken)).Should().Be(2);
                throw new InvalidOperationException("caller failed");
            });
        await throwing.Should().ThrowAsync<InvalidOperationException>().WithMessage("caller failed");

        (await store.GetAsync(s1Live.ChallengeId, AbortToken)).Should().NotBeNull();
        (await store.GetAsync(s1Revoked.ChallengeId, AbortToken)).Should().NotBeNull();

        // An explicit rollback leaves every challenge intact too.
        await _RunAsync(host, async unit =>
        {
            (await unit.Challenges.DeleteForSubjectsAsync(deleteS1, AbortToken)).Should().Be(2);
            await unit.RollbackAsync();
        });

        (await store.GetAsync(s1Live.ChallengeId, AbortToken)).Should().NotBeNull();
        (await store.GetAsync(s1Revoked.ChallengeId, AbortToken)).Should().NotBeNull();

        // A committing block sees its own deletes and removes the rows on commit, including a challenge issued in the same unit.
        ChallengeIssued sameUnit = null!;
        await _RunAsync(host, async unit =>
        {
            sameUnit = await unit.Challenges.IssueAsync(
                _MakeInvite("uow-same-unit@example.com", "s1") with
                {
                    TenantId = "t1",
                },
                AbortToken
            );
            (await unit.Challenges.DeleteForSubjectsAsync(deleteS1, AbortToken)).Should().Be(3);
            (await unit.Challenges.DeleteForSubjectsAsync(deleteS1, AbortToken)).Should().Be(0);
            (
                await unit.Challenges.VerifyAsync(
                    new ChallengeVerifyRequest
                    {
                        ChallengeId = s1Live.ChallengeId,
                        Purpose = _Invite,
                        Secret = s1Live.Secret,
                        TenantId = "t1",
                    },
                    AbortToken
                )
            )
                .FailureReason.Should()
                .Be(ChallengeVerifyFailureReason.NotFound);
            (
                await unit.Challenges.VerifyByTargetAsync(
                    new ChallengeVerifyByTargetRequest
                    {
                        Purpose = _Invite,
                        Target = "uow-live@example.com",
                        Secret = s1Live.Secret,
                        TenantId = "t1",
                    },
                    AbortToken
                )
            )
                .FailureReason.Should()
                .Be(ChallengeVerifyFailureReason.NotFound);
        });

        (await store.GetAsync(s1Live.ChallengeId, AbortToken)).Should().BeNull();
        (await store.GetAsync(s1Revoked.ChallengeId, AbortToken)).Should().BeNull();
        (await store.GetAsync(sameUnit.ChallengeId, AbortToken)).Should().BeNull();
        (
            await challenges.ListForSubjectsAsync(
                new ChallengeListQuery
                {
                    Purpose = _Invite,
                    SubjectIds = ["s1"],
                    IncludeEnded = true,
                },
                AbortToken
            )
        )
            .TotalCount.Should()
            .Be(0);
        (
            await challenges.ListForSubjectsAsync(
                new ChallengeListQuery
                {
                    Purpose = otherPurpose,
                    SubjectIds = ["s1"],
                    IncludeEnded = true,
                },
                AbortToken
            )
        )
            .TotalCount.Should()
            .Be(0);
        (await store.GetAsync(s2Live.ChallengeId, AbortToken)).Should().NotBeNull();
    }

    [Fact]
    public async Task should_preserve_live_totp_replay_markers_and_delete_expired_ones()
    {
        await using var host = await CreateHostAsync();
        var challenges = host.Services.GetRequiredService<IChallengeService>();
        var store = host.Services.GetRequiredService<IChallengeStore>();
        var liveMarkerId = Guid.CreateVersion7();
        var expiredMarkerId = Guid.CreateVersion7();

        (
            await store.TryAcquireReplayMarkerAsync(
                expiredMarkerId,
                ChallengePurpose.TotpReplay,
                "expired-digest",
                subjectId: "s1",
                TimeSpan.FromMinutes(1),
                AbortToken
            )
        )
            .Should()
            .BeTrue();

        await host.AdvanceAsync(TimeSpan.FromMinutes(2), AbortToken);

        (
            await store.TryAcquireReplayMarkerAsync(
                liveMarkerId,
                ChallengePurpose.TotpReplay,
                "live-digest",
                subjectId: "s1",
                TimeSpan.FromMinutes(5),
                AbortToken
            )
        )
            .Should()
            .BeTrue();
        var invite = await challenges.IssueAsync(_MakeInvite("m@example.com", "s1"), AbortToken);

        // Unfiltered delete removes the challenge and the expired marker, but preserves the live replay marker.
        var deleted = await challenges.DeleteForSubjectsAsync(
            new ChallengeDeleteRequest { SubjectIds = ["s1"] },
            AbortToken
        );
        deleted.Should().Be(2);
        (await store.GetAsync(invite.ChallengeId, AbortToken)).Should().BeNull();
        (await store.GetAsync(expiredMarkerId, AbortToken)).Should().BeNull();
        (await store.GetAsync(liveMarkerId, AbortToken)).Should().NotBeNull();

        // Explicitly targeting TotpReplay still preserves the live marker, autonomously and inside a unit.
        (
            await challenges.DeleteForSubjectsAsync(
                new ChallengeDeleteRequest { SubjectIds = ["s1"], Purpose = ChallengePurpose.TotpReplay },
                AbortToken
            )
        )
            .Should()
            .Be(0);
        await _RunAsync(host, async unit =>
        {
            (
                await unit.Challenges.DeleteForSubjectsAsync(
                    new ChallengeDeleteRequest { SubjectIds = ["s1"], Purpose = ChallengePurpose.TotpReplay },
                    AbortToken
                )
            )
                .Should()
                .Be(0);
            (
                await unit.Challenges.DeleteForSubjectsAsync(
                    new ChallengeDeleteRequest { SubjectIds = ["s1"] },
                    AbortToken
                )
            )
                .Should()
                .Be(0);
        });

        // The live marker still blocks replay inside its window.
        (
            await store.TryAcquireReplayMarkerAsync(
                liveMarkerId,
                ChallengePurpose.TotpReplay,
                "live-digest",
                subjectId: "s1",
                TimeSpan.FromMinutes(5),
                AbortToken
            )
        )
            .Should()
            .BeFalse();

        // Once expired on the store clock, it is deleted inside a unit too.
        await host.AdvanceAsync(TimeSpan.FromMinutes(6), AbortToken);
        await _RunAsync(host, async unit =>
        {
            (
                await unit.Challenges.DeleteForSubjectsAsync(
                    new ChallengeDeleteRequest { SubjectIds = ["s1"], Purpose = ChallengePurpose.TotpReplay },
                    AbortToken
                )
            )
                .Should()
                .Be(1);
        });
        (await store.GetAsync(liveMarkerId, AbortToken)).Should().BeNull();
    }

    [Fact]
    public async Task should_delete_challenges_at_the_maximum_subject_batch_size()
    {
        await using var host = await CreateHostAsync();
        var challenges = host.Services.GetRequiredService<IChallengeService>();
        var store = host.Services.GetRequiredService<IChallengeStore>();
        var subjectIds = Enumerable
            .Range(0, ChallengeFieldLimits.DeleteSubjectIdsMaxCount)
            .Select(static i => $"batch-subject-{i}")
            .ToArray();

        var first = await challenges.IssueAsync(_MakeInvite("first@example.com", subjectIds[0]), AbortToken);
        var last = await challenges.IssueAsync(_MakeInvite("last@example.com", subjectIds[^1]), AbortToken);
        var outside = await challenges.IssueAsync(_MakeInvite("outside@example.com", "outside-subject"), AbortToken);

        var deleted = await challenges.DeleteForSubjectsAsync(
            new ChallengeDeleteRequest { SubjectIds = subjectIds },
            AbortToken
        );

        deleted.Should().Be(2);
        (await store.GetAsync(first.ChallengeId, AbortToken)).Should().BeNull();
        (await store.GetAsync(last.ChallengeId, AbortToken)).Should().BeNull();
        (await store.GetAsync(outside.ChallengeId, AbortToken)).Should().NotBeNull();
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
