// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Authentication;

/// <summary>
/// Verifies one credential kind and returns a <see cref="VerifiedSubject"/> with its authentication method proofs.
/// Verifiers never issue sessions or tokens, so both Headless sessions and OpenIddict custom grants can call them.
/// </summary>
/// <typeparam name="TCredential">The credential payload verified by this implementation.</typeparam>
[PublicAPI]
public interface ICredentialVerifier<in TCredential>
{
    /// <summary>Verifies <paramref name="credential"/> and returns the verified subject or a typed failure.</summary>
    Task<CredentialVerificationResult> VerifyAsync(
        TCredential credential,
        CredentialVerificationContext context,
        CancellationToken cancellationToken
    );
}
