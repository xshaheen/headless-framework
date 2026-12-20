// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Authentication;

/// <summary>Credential payload for WebAuthn / FIDO2 passkey assertion verification.</summary>
[PublicAPI]
public sealed record PasskeyCredential
{
    /// <summary>JSON-serialized <c>PublicKeyCredential</c> assertion returned by the authenticator.</summary>
    public required string CredentialJson { get; init; }

    /// <summary>
    /// Optional serialized assertion ceremony state. When <see langword="null"/>, the Identity verifier delegates to
    /// <c>SignInManager.PerformPasskeyAssertionAsync</c> using the ambient HTTP ceremony cookie.
    /// </summary>
    public string? AssertionState { get; init; }
}
