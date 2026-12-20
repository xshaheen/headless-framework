// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Authentication;

/// <summary>
/// Manages administrator impersonation sessions bound to the administrator's session chain and emitting RFC 8693
/// <c>act</c> claims.
/// </summary>
[PublicAPI]
public interface IImpersonationManager
{
    /// <summary>
    /// Starts an impersonation session bound to <see cref="ImpersonationStartRequest.ImpersonatorSessionId"/>.
    /// Throws <see cref="InvalidOperationException"/> if the impersonator session is inactive or if the resulting
    /// actor chain exceeds <see cref="SessionFieldLimits.MaxActorChainDepth"/>.
    /// </summary>
    Task<SessionIssued> StartAsync(ImpersonationStartRequest request, CancellationToken cancellationToken = default);

    /// <summary>Ends an impersonation session without revoking the administrator's own session chain.</summary>
    Task<bool> StopAsync(Guid impersonationSessionId, CancellationToken cancellationToken = default);
}
