// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Encryption;

/// <summary>Invalidates the data keys cached by this host.</summary>
[PublicAPI]
public interface IDataKeyCacheInvalidator
{
    /// <summary>
    /// Evicts every unwrapped data and lookup key and every cached active key id. Operations already using a key
    /// can finish. The store and other hosts are unaffected.
    /// </summary>
    void Clear();
}
