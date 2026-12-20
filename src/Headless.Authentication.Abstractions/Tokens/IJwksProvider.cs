// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Authentication;

/// <summary>Exposes the active and previous public signing keys as a JWKS document.</summary>
[PublicAPI]
public interface IJwksProvider
{
    /// <summary>Returns the current JWKS document containing only public keys (symmetric keys are never exported).</summary>
    Task<JwksDocument> GetJwksAsync(CancellationToken cancellationToken = default);
}
