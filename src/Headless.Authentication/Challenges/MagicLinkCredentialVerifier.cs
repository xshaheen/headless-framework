// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Headless.Authentication;

/// <summary>
/// Verifies a single-use magic-link opaque challenge token and returns a <see cref="VerifiedSubject"/> with a
/// <c>link</c> proof. Issues no sessions or tokens.
/// </summary>
internal sealed class MagicLinkCredentialVerifier(IChallengeService challengeService, TimeProvider timeProvider)
    : ICredentialVerifier<MagicLinkCredential>
{
    private readonly IChallengeService _challengeService = Argument.IsNotNull(challengeService);
    private readonly TimeProvider _timeProvider = Argument.IsNotNull(timeProvider);

    public async Task<CredentialVerificationResult> VerifyAsync(
        MagicLinkCredential credential,
        CredentialVerificationContext context,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(credential);
        Argument.IsNotNull(context);

        var result = await _challengeService
            .VerifyOpaqueTokenAsync(
                new ChallengeVerifyOpaqueTokenRequest
                {
                    Purpose = credential.Purpose,
                    Token = credential.Token,
                    TenantId = context.TenantId,
                    SubjectStamp = credential.SubjectStamp,
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        if (!result.Succeeded || result.Challenge is null)
        {
            return OtpCredentialVerifier.MapFailure(result);
        }

        var challenge = result.Challenge;
        var provedAt = challenge.ConsumedAt ?? _timeProvider.GetUtcNow();

        var subject = new VerifiedSubject
        {
            SubjectId = challenge.SubjectId ?? challenge.Target,
            TenantId = challenge.TenantId,
            Proofs =
            [
                new AuthenticationMethodProof
                {
                    Method = AuthenticationMethodNames.MagicLink,
                    AssuranceLevel = AssuranceLevel.Aal1,
                    ProvedAt = provedAt,
                    Category = AuthenticationFactorCategory.Possession,
                },
            ],
        };

        return CredentialVerificationResult.Success(subject, challenge);
    }
}
