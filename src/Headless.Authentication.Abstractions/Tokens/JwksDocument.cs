// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json.Serialization;

namespace Headless.Authentication;

/// <summary>RFC 7517 JSON Web Key Set document published at a JWKS endpoint.</summary>
[PublicAPI]
public sealed record JwksDocument
{
    [JsonPropertyName("keys")]
    public required IReadOnlyList<JwkKey> Keys { get; init; }
}
