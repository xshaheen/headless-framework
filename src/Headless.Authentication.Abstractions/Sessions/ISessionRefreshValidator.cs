// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Authentication;

#pragma warning disable MA0048 // Topic file: pre-rotation validation context, result, and hook interface.

/// <summary>Context passed to <see cref="ISessionRefreshValidator"/> after HMAC verification and before rotation.</summary>
[PublicAPI]
public sealed record SessionRefreshValidationContext
{
    public required SessionRecord Session { get; init; }
    public required SessionRefreshRequest Request { get; init; }
}

/// <summary>Decision returned by <see cref="ISessionRefreshValidator"/>.</summary>
[PublicAPI]
public sealed record SessionRefreshValidationResult
{
    public required bool Allowed { get; init; }

    /// <summary>When <see langword="true"/> and <see cref="Allowed"/> is <see langword="false"/>, revokes the session chain.</summary>
    public bool RevokeSession { get; init; }

    /// <summary>Revocation reason recorded when <see cref="RevokeSession"/> is <see langword="true"/>.</summary>
    public SessionRevocationReason RevocationReason { get; init; } = SessionRevocationReason.Other;

    /// <summary>Optional detail returned on <see cref="SessionRefreshResult.RejectionDetail"/> and recorded on revocation.</summary>
    public string? Detail { get; init; }

    public static SessionRefreshValidationResult Allow() => new() { Allowed = true };

    public static SessionRefreshValidationResult Reject(
        string? detail = null,
        bool revokeSession = false,
        SessionRevocationReason revocationReason = SessionRevocationReason.Other
    ) =>
        new()
        {
            Allowed = false,
            Detail = detail,
            RevokeSession = revokeSession,
            RevocationReason = revocationReason,
        };
}

/// <summary>
/// Application hook evaluated in <see cref="ISessionManager.RefreshAsync"/> after the refresh token's HMAC verifies
/// and before the store commits generation rotation, so locked, suspended, or security-stamp-mismatched accounts are
/// refused without advancing the generation counter.
/// </summary>
/// <remarks>
/// It does not run for a replayed refresh token, which revokes the session whatever the application would decide.
/// <c>unit.Sessions.RefreshAsync</c> runs it too, from a new service scope and outside the unit's transaction, before the
/// caller's own guard. Do not read a row there that the unit has already changed: the read can wait for the unit.
/// The new scope carries no scoped state of the caller. A revocation the validator asks for is part of the unit, and is
/// applied again when the unit rolls back.
/// </remarks>
[PublicAPI]
public interface ISessionRefreshValidator
{
    Task<SessionRefreshValidationResult> ValidateAsync(
        SessionRefreshValidationContext context,
        CancellationToken cancellationToken
    );
}
