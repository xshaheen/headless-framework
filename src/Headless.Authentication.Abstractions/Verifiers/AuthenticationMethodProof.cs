// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Authentication;

/// <summary>Records when a single authentication factor was proved and the assurance level it provides.</summary>
[PublicAPI]
public sealed record AuthenticationMethodProof
{
    /// <summary>Authentication method reference (<c>amr</c>) identifier, see <see cref="AuthenticationMethodNames"/>.</summary>
    public required string Method { get; init; }

    /// <summary>Assurance level contributed by this factor.</summary>
    public required AssuranceLevel AssuranceLevel { get; init; }

    /// <summary>UTC instant when this factor was proved. Carried across session rotations for step-up checks.</summary>
    public required DateTimeOffset ProvedAt { get; init; }
}
