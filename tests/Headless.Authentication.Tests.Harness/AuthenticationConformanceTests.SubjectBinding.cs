// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Authentication;
using Headless.UnitOfWork;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

public abstract partial class AuthenticationConformanceTests<TFixture>
{
    private const string _PhoneChange = "phone-change";

    [Theory]
    [InlineData("s2")]
    [InlineData(null)]
    public async Task should_refuse_a_bound_challenge_and_count_the_attempt_when_the_subject_stamp_differs(
        string? currentStamp
    )
    {
        await using var host = await CreateHostAsync();
        var challenges = host.Services.GetRequiredService<IChallengeService>();
        var store = host.Services.GetRequiredService<IChallengeStore>();
        var issued = await challenges.IssueAsync(
            _MakePhoneChange("+15550000001") with
            {
                SubjectStamp = "s1",
                MaxAttempts = 3,
            },
            AbortToken
        );
        var request = _MakeVerify(issued) with { SubjectStamp = currentStamp };

        var peeked = await challenges.PeekAsync(request, AbortToken);
        peeked.FailureReason.Should().Be(ChallengeVerifyFailureReason.SubjectStampChanged);
        peeked.RemainingAttempts.Should().Be(3);
        (await store.GetAsync(issued.ChallengeId, AbortToken))!.Attempts.Should().Be(0);

        var refused = await challenges.VerifyAsync(request, AbortToken);
        refused.Succeeded.Should().BeFalse();
        refused.FailureReason.Should().Be(ChallengeVerifyFailureReason.SubjectStampChanged);
        refused.RemainingAttempts.Should().Be(2);

        var stored = await store.GetAsync(issued.ChallengeId, AbortToken);
        stored!.Attempts.Should().Be(1);
        stored.ConsumedAt.Should().BeNull();

        var refusedByTarget = await challenges.VerifyByTargetAsync(
            new ChallengeVerifyByTargetRequest
            {
                Purpose = _PhoneChange,
                Target = issued.Target,
                Secret = issued.Secret,
                SubjectStamp = currentStamp,
            },
            AbortToken
        );
        refusedByTarget.FailureReason.Should().Be(ChallengeVerifyFailureReason.SubjectStampChanged);
        refusedByTarget.RemainingAttempts.Should().Be(1);

        // The refusals did not spend the challenge: the subject's own stamp still verifies it.
        var verified = await challenges.VerifyAsync(request with { SubjectStamp = "s1" }, AbortToken);
        verified.Succeeded.Should().BeTrue();
    }

    [Fact]
    public async Task should_exhaust_a_bound_challenge_when_the_subject_stamp_keeps_differing()
    {
        await using var host = await CreateHostAsync();
        var challenges = host.Services.GetRequiredService<IChallengeService>();
        var issued = await challenges.IssueAsync(
            _MakePhoneChange("+15550000001") with
            {
                SubjectStamp = "s1",
                MaxAttempts = 1,
            },
            AbortToken
        );
        var request = _MakeVerify(issued);

        var refused = await challenges.VerifyAsync(request with { SubjectStamp = "s2" }, AbortToken);
        refused.FailureReason.Should().Be(ChallengeVerifyFailureReason.SubjectStampChanged);
        refused.RemainingAttempts.Should().Be(0);

        var exhausted = await challenges.VerifyAsync(request with { SubjectStamp = "s1" }, AbortToken);
        exhausted.FailureReason.Should().Be(ChallengeVerifyFailureReason.MaxAttemptsExceeded);
    }

    [Fact]
    public async Task should_not_reveal_a_changed_stamp_to_a_caller_without_the_secret()
    {
        await using var host = await CreateHostAsync();
        var challenges = host.Services.GetRequiredService<IChallengeService>();
        var issued = await challenges.IssueAsync(
            _MakePhoneChange("+15550000001") with
            {
                SubjectStamp = "s1",
            },
            AbortToken
        );
        var guess = _MakeVerify(issued) with { Secret = "not-the-code", SubjectStamp = "s2" };

        (await challenges.PeekAsync(guess, AbortToken))
            .FailureReason.Should()
            .Be(ChallengeVerifyFailureReason.InvalidSecret);
        (await challenges.VerifyAsync(guess, AbortToken))
            .FailureReason.Should()
            .Be(ChallengeVerifyFailureReason.InvalidSecret);
    }

    [Fact]
    public async Task should_verify_by_target_when_the_subject_stamp_matches()
    {
        await using var host = await CreateHostAsync();
        var challenges = host.Services.GetRequiredService<IChallengeService>();
        var issued = await challenges.IssueAsync(
            _MakePhoneChange("+15550000001") with
            {
                SubjectStamp = "s1",
            },
            AbortToken
        );

        var verified = await challenges.VerifyByTargetAsync(
            new ChallengeVerifyByTargetRequest
            {
                Purpose = _PhoneChange,
                Target = issued.Target,
                Secret = issued.Secret,
                SubjectStamp = "s1",
            },
            AbortToken
        );

        verified.Succeeded.Should().BeTrue();
        verified.Challenge!.ChallengeId.Should().Be(issued.ChallengeId);
    }

    [Theory]
    [InlineData("s1")]
    [InlineData(null)]
    public async Task should_verify_an_unbound_challenge_whatever_stamp_is_given(string? currentStamp)
    {
        await using var host = await CreateHostAsync();
        var challenges = host.Services.GetRequiredService<IChallengeService>();
        var issued = await challenges.IssueAsync(_MakePhoneChange("+15550000001"), AbortToken);
        var request = _MakeVerify(issued) with { SubjectStamp = currentStamp };

        (await challenges.PeekAsync(request, AbortToken)).Succeeded.Should().BeTrue();
        (await challenges.VerifyAsync(request, AbortToken)).Succeeded.Should().BeTrue();
    }

    [Fact]
    public async Task should_check_the_subject_stamp_of_an_opaque_token()
    {
        await using var host = await CreateHostAsync();
        var challenges = host.Services.GetRequiredService<IChallengeService>();
        var issued = await challenges.IssueAsync(
            _MakePhoneChange("user-1@example.com") with
            {
                SecretKind = ChallengeSecretKind.OpaqueToken,
                SubjectStamp = "s1",
            },
            AbortToken
        );
        var current = new ChallengeVerifyOpaqueTokenRequest
        {
            Purpose = _PhoneChange,
            Token = issued.Secret,
            SubjectStamp = "s1",
        };
        var stale = current with { SubjectStamp = "s2" };

        (await challenges.PeekOpaqueTokenAsync(stale, AbortToken))
            .FailureReason.Should()
            .Be(ChallengeVerifyFailureReason.SubjectStampChanged);
        (await challenges.VerifyOpaqueTokenAsync(stale, AbortToken))
            .FailureReason.Should()
            .Be(ChallengeVerifyFailureReason.SubjectStampChanged);

        // The overload without a stamp refuses a bound token instead of skipping the check.
        (await challenges.VerifyOpaqueTokenAsync(_PhoneChange, issued.Secret, cancellationToken: AbortToken))
            .FailureReason.Should()
            .Be(ChallengeVerifyFailureReason.SubjectStampChanged);

        (await challenges.PeekOpaqueTokenAsync(current, AbortToken)).Succeeded.Should().BeTrue();
        (await challenges.VerifyOpaqueTokenAsync(current, AbortToken)).Succeeded.Should().BeTrue();
    }

    [Fact]
    public async Task should_pass_the_subject_stamp_through_the_credential_verifiers()
    {
        await using var host = await CreateHostAsync();
        await using var scope = host.Services.CreateAsyncScope();
        var challenges = host.Services.GetRequiredService<IChallengeService>();
        var otpVerifier = scope.ServiceProvider.GetRequiredService<ICredentialVerifier<OtpCredential>>();
        var linkVerifier = scope.ServiceProvider.GetRequiredService<ICredentialVerifier<MagicLinkCredential>>();
        var context = CredentialVerificationContext.Empty;

        var byId = await challenges.IssueAsync(_MakeOtpBoundTo("s1", "+15550000001"), AbortToken);
        var byIdCredential = new OtpCredential
        {
            ChallengeId = byId.ChallengeId,
            Code = byId.Secret,
            SubjectStamp = "s2",
        };
        (await otpVerifier.VerifyAsync(byIdCredential, context, AbortToken))
            .FailureReason.Should()
            .Be(CredentialVerificationFailureReason.InvalidCredentials);
        (await otpVerifier.VerifyAsync(byIdCredential with { SubjectStamp = "s1" }, context, AbortToken))
            .Succeeded.Should()
            .BeTrue();

        var byTarget = await challenges.IssueAsync(_MakeOtpBoundTo("s1", "+15550000002"), AbortToken);
        var byTargetCredential = new OtpCredential
        {
            Target = byTarget.Target,
            Code = byTarget.Secret,
            SubjectStamp = "s2",
        };
        (await otpVerifier.VerifyAsync(byTargetCredential, context, AbortToken)).Succeeded.Should().BeFalse();
        (await otpVerifier.VerifyAsync(byTargetCredential with { SubjectStamp = "s1" }, context, AbortToken))
            .Succeeded.Should()
            .BeTrue();

        var link = await challenges.IssueAsync(
            _MakeOtpBoundTo("s1", "user-1@example.com") with
            {
                Purpose = ChallengePurpose.SignInMagicLink,
                SecretKind = ChallengeSecretKind.OpaqueToken,
            },
            AbortToken
        );
        var linkCredential = new MagicLinkCredential { Token = link.Secret, SubjectStamp = "s2" };
        (await linkVerifier.VerifyAsync(linkCredential, context, AbortToken)).Succeeded.Should().BeFalse();
        (await linkVerifier.VerifyAsync(linkCredential with { SubjectStamp = "s1" }, context, AbortToken))
            .Succeeded.Should()
            .BeTrue();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("tenant-a")]
    public async Task should_leave_only_the_newest_challenge_of_a_subject_when_superseding_per_subject(string? tenantId)
    {
        await using var host = await CreateHostAsync();
        var challenges = host.Services.GetRequiredService<IChallengeService>();
        var store = host.Services.GetRequiredService<IChallengeStore>();
        var request = _MakePhoneChange("+15550000001") with { TenantId = tenantId };

        var first = await challenges.IssueAsync(request, AbortToken);
        var otherPurpose = await challenges.IssueAsync(request with { Purpose = "email-change" }, AbortToken);
        var otherSubject = await challenges.IssueAsync(
            request with
            {
                SubjectId = "user-2",
                Target = "+15550000009",
            },
            AbortToken
        );
        var otherTenant = await challenges.IssueAsync(
            request with
            {
                TenantId = tenantId is null ? "tenant-a" : null,
                Target = "+15550000008",
            },
            AbortToken
        );

        var second = await challenges.IssueAsync(
            request with
            {
                Target = "+15550000002",
                InvalidateExistingForSubject = true,
            },
            AbortToken
        );

        (await challenges.VerifyAsync(_MakeVerify(first), AbortToken))
            .FailureReason.Should()
            .Be(ChallengeVerifyFailureReason.Revoked);
        (await challenges.VerifyAsync(_MakeVerify(second), AbortToken)).Succeeded.Should().BeTrue();

        foreach (var untouched in new[] { otherPurpose, otherSubject, otherTenant })
        {
            (await store.GetAsync(untouched.ChallengeId, AbortToken))!.RevokedAt.Should().BeNull();
        }
    }

    [Fact]
    public async Task should_keep_the_challenges_of_other_targets_when_not_superseding_per_subject()
    {
        await using var host = await CreateHostAsync();
        var challenges = host.Services.GetRequiredService<IChallengeService>();

        var first = await challenges.IssueAsync(_MakePhoneChange("+15550000001"), AbortToken);
        await challenges.IssueAsync(_MakePhoneChange("+15550000002"), AbortToken);

        (await challenges.VerifyAsync(_MakeVerify(first), AbortToken)).Succeeded.Should().BeTrue();
    }

    [Fact]
    public async Task should_leave_one_active_challenge_under_concurrent_issue_when_superseding_per_subject()
    {
        await using var host = await CreateHostAsync();
        var challenges = host.Services.GetRequiredService<IChallengeService>();
        var store = host.Services.GetRequiredService<IChallengeStore>();

        var issued = await Task.WhenAll(
            Enumerable
                .Range(0, 10)
                .Select(i =>
                    challenges.IssueAsync(
                        _MakePhoneChange(string.Create(CultureInfo.InvariantCulture, $"+1555000000{i}")) with
                        {
                            InvalidateExistingForSubject = true,
                        },
                        AbortToken
                    )
                )
        );

        var active = 0;

        foreach (var challenge in issued)
        {
            if ((await store.GetAsync(challenge.ChallengeId, AbortToken))!.RevokedAt is null)
            {
                active++;
            }
        }

        active.Should().Be(1);
    }

    [Fact]
    public async Task should_not_deadlock_when_units_supersede_each_others_live_targets()
    {
        const int targets = 8;
        await using var host = await CreateHostAsync();
        var challenges = host.Services.GetRequiredService<IChallengeService>();
        var factory = host.Services.GetRequiredService<IUnitOfWorkFactory>();
        var requests = Enumerable
            .Range(0, targets)
            .Select(static i => _MakePhoneChange(string.Create(CultureInfo.InvariantCulture, $"+1555000000{i}")))
            .ToList();

        for (var round = 0; round < 5; round++)
        {
            // Every target starts with a live challenge, so each issue updates rows that every other one also revokes.
            foreach (var request in requests)
            {
                await challenges.IssueAsync(request, AbortToken);
            }

            // Units rather than autonomous calls, because the store retries its own transaction after a deadlock.
            await Task.WhenAll(requests.Select((request, i) => issueInUnitAsync(request, requests[(i + 1) % targets])));
        }

        async Task issueInUnitAsync(ChallengeIssueRequest first, ChallengeIssueRequest second)
        {
            await using var unit = await Fixture.BeginUnitAsync(factory, AbortToken);
            await unit.Unit.Challenges.IssueAsync(first with { InvalidateExistingForSubject = true }, AbortToken);
            // A second target in the same unit needs a lock that a waiting unit must not already hold.
            await unit.Unit.Challenges.IssueAsync(second with { InvalidateExistingForSubject = true }, AbortToken);
            await unit.CommitAsync(AbortToken);
        }
    }

    [Fact]
    public async Task should_supersede_an_earlier_challenge_of_the_same_unit()
    {
        await using var host = await CreateHostAsync();
        var store = host.Services.GetRequiredService<IChallengeStore>();
        ChallengeIssued first = null!;
        ChallengeIssued second = null!;

        await _RunAsync(host, async unit =>
        {
            var request = _MakePhoneChange("+15550000001") with { InvalidateExistingForSubject = true };
            first = await unit.Challenges.IssueAsync(request, AbortToken);
            second = await unit.Challenges.IssueAsync(request with { Target = "+15550000002" }, AbortToken);
        });

        (await store.GetAsync(first.ChallengeId, AbortToken))!.RevokedAt.Should().NotBeNull();
        (await store.GetAsync(second.ChallengeId, AbortToken))!.RevokedAt.Should().BeNull();
    }

    [Fact]
    public async Task should_refuse_a_store_create_that_supersedes_without_a_subject_before_any_revoke()
    {
        await using var host = await CreateHostAsync();
        var challenges = host.Services.GetRequiredService<IChallengeService>();
        var store = host.Services.GetRequiredService<IChallengeStore>();
        var existing = await challenges.IssueAsync(_MakePhoneChange("+15550000001"), AbortToken);
        var create = new ChallengeStoreCreateRequest
        {
            ChallengeId = Guid.NewGuid(),
            Purpose = _PhoneChange,
            Target = existing.Target,
            SecretHash = new byte[32],
            KeyId = "k1",
            TimeToLive = TimeSpan.FromMinutes(5),
            MaxAttempts = 5,
            InvalidateExistingForTarget = true,
            InvalidateExistingForSubject = true,
        };

        await store.Awaiting(x => x.CreateAsync(create, AbortToken)).Should().ThrowAsync<ArgumentException>();

        (await store.GetAsync(existing.ChallengeId, AbortToken))!.RevokedAt.Should().BeNull();
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData(null)]
    public async Task should_refuse_an_unusable_stamp_on_every_verify_path(string? blank)
    {
        await using var host = await CreateHostAsync();
        var challenges = host.Services.GetRequiredService<IChallengeService>();
        var issued = await challenges.IssueAsync(_MakePhoneChange("+15550000001"), AbortToken);
        // A null case stands for a stamp one character past the limit.
        var stamp = blank ?? new string('s', ChallengeFieldLimits.SubjectStampMaxLength + 1);
        var byId = _MakeVerify(issued) with { SubjectStamp = stamp };
        var byToken = new ChallengeVerifyOpaqueTokenRequest
        {
            Purpose = _PhoneChange,
            Token = "malformed",
            SubjectStamp = stamp,
        };
        var byTarget = new ChallengeVerifyByTargetRequest
        {
            Purpose = _PhoneChange,
            Target = issued.Target,
            Secret = issued.Secret,
            SubjectStamp = stamp,
        };

        await challenges.Awaiting(x => x.PeekAsync(byId, AbortToken)).Should().ThrowAsync<ArgumentException>();
        await challenges.Awaiting(x => x.VerifyAsync(byId, AbortToken)).Should().ThrowAsync<ArgumentException>();
        await challenges
            .Awaiting(x => x.VerifyByTargetAsync(byTarget, AbortToken))
            .Should()
            .ThrowAsync<ArgumentException>();
        await challenges
            .Awaiting(x => x.PeekOpaqueTokenAsync(byToken, AbortToken))
            .Should()
            .ThrowAsync<ArgumentException>();
        await challenges
            .Awaiting(x => x.VerifyOpaqueTokenAsync(byToken, AbortToken))
            .Should()
            .ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task should_bind_to_a_stamp_of_the_maximum_length()
    {
        await using var host = await CreateHostAsync();
        var challenges = host.Services.GetRequiredService<IChallengeService>();
        var stamp = new string('s', ChallengeFieldLimits.SubjectStampMaxLength);
        var issued = await challenges.IssueAsync(
            _MakePhoneChange("+15550000001") with
            {
                SubjectStamp = stamp,
            },
            AbortToken
        );

        (await challenges.VerifyAsync(_MakeVerify(issued) with { SubjectStamp = stamp }, AbortToken))
            .Succeeded.Should()
            .BeTrue();
    }

    [Fact]
    public async Task should_supersede_per_subject_only_when_the_unit_commits()
    {
        await using var host = await CreateHostAsync();
        var challenges = host.Services.GetRequiredService<IChallengeService>();
        var store = host.Services.GetRequiredService<IChallengeStore>();
        var existing = await challenges.IssueAsync(_MakePhoneChange("+15550000001"), AbortToken);
        var request = _MakePhoneChange("+15550000002") with
        {
            InvalidateExistingForSubject = true,
            SubjectStamp = "s1",
        };

        await _RunAsync(host, async unit =>
        {
            await unit.Challenges.IssueAsync(request, AbortToken);
            await unit.RollbackAsync();
        });

        (await store.GetAsync(existing.ChallengeId, AbortToken))!.RevokedAt.Should().BeNull();

        ChallengeIssued committed = null!;
        await _RunAsync(host, async unit =>
        {
            committed = await unit.Challenges.IssueAsync(request, AbortToken);
        });

        (await store.GetAsync(existing.ChallengeId, AbortToken))!.RevokedAt.Should().NotBeNull();
        (await challenges.VerifyAsync(_MakeVerify(committed), AbortToken))
            .FailureReason.Should()
            .Be(ChallengeVerifyFailureReason.SubjectStampChanged);
    }

    [Fact]
    public async Task should_refuse_invalid_subject_bindings_before_a_write()
    {
        await using var host = await CreateHostAsync();
        var challenges = host.Services.GetRequiredService<IChallengeService>();
        var request = _MakePhoneChange("+15550000001");
        var existing = await challenges.IssueAsync(request, AbortToken);

        await challenges
            .Awaiting(x =>
                x.IssueAsync(request with { SubjectId = null, InvalidateExistingForSubject = true }, AbortToken)
            )
            .Should()
            .ThrowAsync<ArgumentException>();

        // A blank stamp is a caller's mistake; treating it as "no stamp" would drop the binding silently.
        await challenges
            .Awaiting(x => x.IssueAsync(request with { SubjectStamp = " " }, AbortToken))
            .Should()
            .ThrowAsync<ArgumentException>();
        await challenges
            .Awaiting(x => x.VerifyAsync(_MakeVerify(existing) with { SubjectStamp = "" }, AbortToken))
            .Should()
            .ThrowAsync<ArgumentException>();

        (await challenges.VerifyAsync(_MakeVerify(existing), AbortToken)).Succeeded.Should().BeTrue();
    }

    private static ChallengeIssueRequest _MakePhoneChange(string target) =>
        new()
        {
            Purpose = _PhoneChange,
            SubjectId = "user-1",
            Target = target,
        };

    private static ChallengeIssueRequest _MakeOtpBoundTo(string stamp, string target) =>
        new()
        {
            Purpose = ChallengePurpose.SignInOtp,
            SubjectId = "user-1",
            Target = target,
            SubjectStamp = stamp,
        };

    private static ChallengeVerifyRequest _MakeVerify(ChallengeIssued issued) =>
        new()
        {
            ChallengeId = issued.ChallengeId,
            Purpose = issued.Purpose,
            Secret = issued.Secret,
        };
}
