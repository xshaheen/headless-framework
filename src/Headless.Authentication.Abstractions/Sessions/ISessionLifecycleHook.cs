// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Authentication;

/// <summary>
/// Optional observer notified on key session lifecycle transitions (issuance, rotation, reuse revocation, and explicit
/// revocation) for auditing, metrics, or outbox event emission.
/// </summary>
[PublicAPI]
public interface ISessionLifecycleHook
{
    Task OnIssuedAsync(SessionRecord session, CancellationToken cancellationToken) => Task.CompletedTask;

    Task OnRotatedAsync(SessionRecord session, bool reusedWithinGrace, CancellationToken cancellationToken) =>
        Task.CompletedTask;

    Task OnReuseDetectedAsync(SessionRecord session, CancellationToken cancellationToken) => Task.CompletedTask;

    Task OnRevokedAsync(
        Guid sessionId,
        SessionRevocationReason reason,
        string? detail,
        CancellationToken cancellationToken
    ) => Task.CompletedTask;
}
