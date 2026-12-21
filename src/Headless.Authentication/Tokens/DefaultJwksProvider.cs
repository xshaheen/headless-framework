// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Headless.Authentication;

internal sealed class DefaultJwksProvider(JwtSigningKeyRegistry keyRegistry) : IJwksProvider
{
    private readonly JwtSigningKeyRegistry _keyRegistry = Argument.IsNotNull(keyRegistry);

    public Task<JwksDocument> GetJwksAsync(string? realm = null, CancellationToken cancellationToken = default)
    {
        var (_, keySet) = _keyRegistry.GetRealm(realm);
        return Task.FromResult(keySet.Jwks);
    }
}
