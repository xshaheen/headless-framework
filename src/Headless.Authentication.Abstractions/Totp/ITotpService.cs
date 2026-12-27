// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Authentication;

/// <summary>
/// Manages RFC 6238 TOTP authenticator enrollment (encrypted at rest via <c>IFieldEncryptor</c> bound to the subject)
/// and hashed single-use recovery codes. Works independently of sessions and ASP.NET Core Identity.
/// </summary>
public interface ITotpService
{
    /// <summary>
    /// Starts a new pending TOTP enrollment or resumes an active pending enrollment created by the same
    /// <see cref="TotpSetupRequest.SessionId"/> and <see cref="TotpSetupRequest.TenantId"/>. Throws
    /// <see cref="InvalidOperationException"/> if the subject already has a confirmed authenticator.
    /// </summary>
    Task<TotpSetupResult> BeginSetupAsync(TotpSetupRequest request, CancellationToken cancellationToken = default);

    /// <summary>
    /// Confirms a pending TOTP setup by verifying <paramref name="code"/>, recording its time step, and generating a
    /// fresh set of single-use recovery codes returned once in plaintext.
    /// </summary>
    Task<TotpConfirmResult> ConfirmSetupAsync(
        string subjectId,
        string code,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Replaces all existing recovery codes for a confirmed authenticator and returns the new plaintext codes once, or
    /// <see langword="null"/> if the subject does not have a confirmed authenticator.
    /// </summary>
    Task<IReadOnlyList<string>?> RegenerateRecoveryCodesAsync(
        string subjectId,
        CancellationToken cancellationToken = default
    );

    /// <summary>Removes the subject's authenticator secret and all recovery codes.</summary>
    Task<bool> DisableAsync(string subjectId, CancellationToken cancellationToken = default);

    /// <summary>Returns the subject's current TOTP enrollment status and remaining recovery-code count.</summary>
    Task<TotpStatus> GetStatusAsync(string subjectId, CancellationToken cancellationToken = default);
}
