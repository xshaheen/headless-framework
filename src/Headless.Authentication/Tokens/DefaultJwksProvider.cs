// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Headless.Authentication;

internal sealed class DefaultJwksProvider(JwtSigningKeySet keySet) : IJwksProvider
{
    private readonly JwtSigningKeySet _keySet = Argument.IsNotNull(keySet);

    public Task<JwksDocument> GetJwksAsync(CancellationToken cancellationToken = default)
    {
        return Task.FromResult(_keySet.Jwks);
    }
}
