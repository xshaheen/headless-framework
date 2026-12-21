// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Authentication;

#pragma warning disable MA0048 // Topic file: impersonation start failure reason, result, and manager contract.

/// <summary>Reason starting an impersonation session failed.</summary>
[PublicAPI]
public enum ImpersonationStartFailureReason
{
    /// <summary>No failure.</summary>
    None = 0,

    /// <summary>The administrator's session chain was not found, expired, or revoked.</summary>
    ImpersonatorSessionInactive = 1,

    /// <summary>Starting impersonation would exceed <see cref="SessionFieldLimits.MaxActorChainDepth"/>.</summary>
    MaxActorChainDepthExceeded = 2,
}

/// <summary>Typed outcome of starting an administrator impersonation session.</summary>
[PublicAPI]
public sealed record ImpersonationStartResult
{
    public required bool Succeeded { get; init; }
    public ImpersonationStartFailureReason? FailureReason { get; init; }
    public SessionIssued? Session { get; init; }

    public static ImpersonationStartResult Success(SessionIssued session) =>
        new() { Succeeded = true, Session = session };

    public static ImpersonationStartResult Failure(ImpersonationStartFailureReason reason) =>
        new() { Succeeded = false, FailureReason = reason };
}

/// <summary>
/// Manages administrator impersonation sessions bound to the administrator's session chain and emitting RFC 8693
/// <c>act</c> claims.
/// </summary>
[PublicAPI]
public interface IImpersonationManager
{
    /// <summary>
    /// Starts an impersonation session bound to <see cref="ImpersonationStartRequest.ImpersonatorSessionId"/>.
    /// Returns a typed failure when the administrator session is inactive or the actor chain depth exceeds
    /// <see cref="SessionFieldLimits.MaxActorChainDepth"/>.
    /// </summary>
    Task<ImpersonationStartResult> StartAsync(
        ImpersonationStartRequest request,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Ends an impersonation session without revoking the administrator's own session chain. When
    /// <paramref name="impersonatorSubjectId"/> is supplied, only stops the session if that actor owns it.
    /// </summary>
    Task<bool> StopAsync(
        Guid impersonationSessionId,
        string? impersonatorSubjectId = null,
        CancellationToken cancellationToken = default
    );
}
