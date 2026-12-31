// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Headless.Authentication;

/// <summary>
/// Verifies an out-of-band one-time passcode challenge and returns a <see cref="VerifiedSubject"/> with <c>otp</c>
/// (and optional delivery-channel) proofs. Issues no sessions or tokens.
/// </summary>
internal sealed class OtpCredentialVerifier(IChallengeService challengeService, TimeProvider timeProvider)
    : ICredentialVerifier<OtpCredential>
{
    private readonly IChallengeService _challengeService = Argument.IsNotNull(challengeService);
    private readonly TimeProvider _timeProvider = Argument.IsNotNull(timeProvider);

    public async Task<CredentialVerificationResult> VerifyAsync(
        OtpCredential credential,
        CredentialVerificationContext context,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(credential);
        Argument.IsNotNull(context);

        ChallengeVerifyResult result;

        if (credential.ChallengeId is { } challengeId && challengeId != Guid.Empty)
        {
            result = await _challengeService
                .VerifyAsync(
                    new ChallengeVerifyRequest
                    {
                        ChallengeId = challengeId,
                        Purpose = credential.Purpose,
                        Secret = credential.Code,
                        TenantId = context.TenantId,
                        SubjectStamp = credential.SubjectStamp,
                    },
                    cancellationToken
                )
                .ConfigureAwait(false);
        }
        else if (!string.IsNullOrWhiteSpace(credential.Target))
        {
            result = await _challengeService
                .VerifyByTargetAsync(
                    new ChallengeVerifyByTargetRequest
                    {
                        Purpose = credential.Purpose,
                        Target = credential.Target,
                        Secret = credential.Code,
                        TenantId = context.TenantId,
                        SubjectStamp = credential.SubjectStamp,
                    },
                    cancellationToken
                )
                .ConfigureAwait(false);
        }
        else
        {
            return CredentialVerificationResult.Failure(
                CredentialVerificationFailureReason.InvalidCredentials,
                "Either ChallengeId or Target must be provided."
            );
        }

        if (!result.Succeeded || result.Challenge is null)
        {
            return MapFailure(result);
        }

        var challenge = result.Challenge;
        var provedAt = challenge.ConsumedAt ?? _timeProvider.GetUtcNow();
        List<AuthenticationMethodProof> proofs =
        [
            new AuthenticationMethodProof
            {
                Method = AuthenticationMethodNames.OneTimePasscode,
                AssuranceLevel = AssuranceLevel.Aal1,
                ProvedAt = provedAt,
                Category = AuthenticationFactorCategory.Possession,
            },
        ];

        if (!string.IsNullOrWhiteSpace(credential.ChannelMethod))
        {
            proofs.Add(
                new AuthenticationMethodProof
                {
                    Method = credential.ChannelMethod,
                    AssuranceLevel = AssuranceLevel.None,
                    ProvedAt = provedAt,
                    Category = AuthenticationFactorCategory.Metadata,
                }
            );
        }

        var subject = new VerifiedSubject
        {
            SubjectId = challenge.SubjectId ?? challenge.Target,
            TenantId = challenge.TenantId,
            Proofs = proofs,
        };

        return CredentialVerificationResult.Success(subject, challenge);
    }

    internal static CredentialVerificationResult MapFailure(ChallengeVerifyResult result)
    {
        var reason = result.FailureReason switch
        {
            ChallengeVerifyFailureReason.Expired => CredentialVerificationFailureReason.Expired,
            ChallengeVerifyFailureReason.AlreadyConsumed => CredentialVerificationFailureReason.ReplayDetected,
            ChallengeVerifyFailureReason.MaxAttemptsExceeded => CredentialVerificationFailureReason.ChallengeExhausted,
            _ => CredentialVerificationFailureReason.InvalidCredentials,
        };

        return CredentialVerificationResult.Failure(reason, remainingAttempts: result.RemainingAttempts);
    }
}
