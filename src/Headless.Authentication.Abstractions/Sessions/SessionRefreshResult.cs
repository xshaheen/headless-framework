// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Authentication;

/// <summary>Outcome of rotating a session chain with a refresh token.</summary>
[PublicAPI]
public sealed record SessionRefreshResult
{
    public required bool Succeeded { get; init; }
    public SessionRefreshFailureReason? FailureReason { get; init; }

    /// <summary>
    /// Gets whether this refresh succeeded via grace-window reissue of the current generation rather than advancing
    /// the generation counter.
    /// </summary>
    public bool ReusedWithinGrace { get; init; }

    public SessionRecord? Session { get; init; }
    public AccessTokenIssued? AccessToken { get; init; }
    public string? RefreshToken { get; init; }

    /// <summary>Optional diagnostic detail supplied by a pre-rotation <see cref="ISessionRefreshValidator"/>.</summary>
    public string? RejectionDetail { get; init; }

    public static SessionRefreshResult Success(
        SessionRecord session,
        AccessTokenIssued accessToken,
        string refreshToken,
        bool reusedWithinGrace = false
    ) =>
        new()
        {
            Succeeded = true,
            ReusedWithinGrace = reusedWithinGrace,
            Session = session,
            AccessToken = accessToken,
            RefreshToken = refreshToken,
        };

    public static SessionRefreshResult Failure(
        SessionRefreshFailureReason reason,
        SessionRecord? session = null,
        string? rejectionDetail = null
    ) =>
        new()
        {
            Succeeded = false,
            FailureReason = reason,
            Session = session,
            RejectionDetail = rejectionDetail,
        };
}
