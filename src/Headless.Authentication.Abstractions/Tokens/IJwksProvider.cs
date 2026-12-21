// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Authentication;

/// <summary>Exposes the active and previous public signing keys as a JWKS document.</summary>
[PublicAPI]
public interface IJwksProvider
{
    /// <summary>
    /// Returns the current JWKS document for the specified <paramref name="realm"/> (or the default realm when
    /// <see langword="null"/>), containing only public asymmetric keys.
    /// </summary>
    Task<JwksDocument> GetJwksAsync(string? realm = null, CancellationToken cancellationToken = default);
}
