// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Authentication;

/// <summary>Lifetime class chosen at sign-in and preserved across every rotation of the session chain.</summary>
[PublicAPI]
public enum SessionLifetimeClass
{
    /// <summary>Standard interactive session (e.g., without "remember me").</summary>
    Standard = 0,

    /// <summary>Longer-lived persistent session (e.g., "remember me" or mobile device).</summary>
    Persistent = 1,

    /// <summary>Short-lived session (e.g., elevated admin session or impersonation).</summary>
    ShortLived = 2,
}
