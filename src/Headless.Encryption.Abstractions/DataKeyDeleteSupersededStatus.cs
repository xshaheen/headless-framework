// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Encryption;

/// <summary>The outcome of <see cref="IDataKeyStore.DeleteSupersededVersionAsync" />.</summary>
public enum DataKeyDeleteSupersededStatus
{
    /// <summary>The version was deleted.</summary>
    Deleted = 1,

    /// <summary>The scope had no such version, or no newer version superseded it; nothing was deleted.</summary>
    NotSuperseded = 2,

    /// <summary>
    /// The required minimum age had not elapsed since the superseding version was created, by the store's clock;
    /// nothing was deleted.
    /// </summary>
    TooEarly = 3,
}
