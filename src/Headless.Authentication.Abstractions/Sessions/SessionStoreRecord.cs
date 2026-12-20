// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Authentication;

/// <summary>Store-level persisted session record including the per-session HMAC salt and key id.</summary>
[PublicAPI]
public sealed record SessionStoreRecord
{
    public required SessionRecord Session { get; init; }
    public required ReadOnlyMemory<byte> SessionSalt { get; init; }
    public required string KeyId { get; init; }
}
