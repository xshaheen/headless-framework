// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Authentication;

/// <summary>
/// Application policy for a concurrent refresh arriving with the immediately preceding generation inside the grace
/// window.
/// </summary>
[PublicAPI]
public enum SessionGracePolicy
{
    /// <summary>Reissue the current generation's refresh token and a fresh access token without advancing generation.</summary>
    Reissue = 0,

    /// <summary>Return a conflict failure (HTTP 409) without revoking the session so the caller can retry or coordinate.</summary>
    Conflict = 1,
}
