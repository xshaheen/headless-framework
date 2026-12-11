// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Messaging.Testing;

/// <summary>Selects which stored rows <see cref="MessagingTestHarness"/> waits on during a reset or batch flush.</summary>
/// <remarks>
/// Additional members may be added in future versions, so consumers that switch on this enum should include a default
/// branch to handle values they do not recognize.
/// </remarks>
[PublicAPI]
public enum StorageWaitScope
{
    /// <summary>
    /// Waits on every in-flight row the storage holds, whichever host stored it. A row another host stored and left
    /// in flight holds the reset until its timeout.
    /// </summary>
    All = 0,

    /// <summary>
    /// Waits only on in-flight rows this host stored or picked up: a publish it stored, a message its consumer took in,
    /// or a row its retry or delayed pickup took over. A row another host stored and abandoned is not awaited until
    /// this host picks it up.
    /// </summary>
    ThisHost = 1,
}
