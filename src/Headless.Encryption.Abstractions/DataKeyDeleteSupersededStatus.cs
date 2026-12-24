// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Encryption;

/// <summary>The outcome of <see cref="IDataKeyStore.DeleteSupersededVersionAsync" />.</summary>
#pragma warning disable CA1008 // Every delete attempt has an outcome, so a zero member would name none.
[PublicAPI]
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
#pragma warning restore CA1008
