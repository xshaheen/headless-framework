// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Encryption;

/// <summary>The outcome of <see cref="IDataKeyStore.TryInsertAsync" />.</summary>
public enum DataKeyInsertResult
{
    /// <summary>The key was inserted.</summary>
    Inserted = 1,

    /// <summary>The scope already has a key of the same kind and version; nothing was written.</summary>
    VersionTaken = 2,

    /// <summary>The scope was shredded and the insert did not ask to reopen it; nothing was written.</summary>
    ScopeShredded = 3,
}
