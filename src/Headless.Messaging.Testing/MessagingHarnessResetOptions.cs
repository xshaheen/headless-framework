// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Messaging.Testing;

/// <summary>
/// Configures one <see cref="MessagingTestHarness.ResetAsync(MessagingHarnessResetOptions, CancellationToken)"/> call.
/// </summary>
public sealed class MessagingHarnessResetOptions
{
    /// <summary>
    /// How long the reset waits for in-flight work to settle, or <see langword="null"/> for
    /// <see cref="MessagingTestHarness.DefaultTimeout"/>. A timed-out reset can spend up to 5 more seconds reading
    /// storage to name what is in flight.
    /// </summary>
    public TimeSpan? Timeout { get; set; }

    /// <summary>
    /// Which stored rows the reset waits on. Defaults to <see cref="StorageWaitScope.All"/>, which waits on every
    /// in-flight row in the storage. Set <see cref="StorageWaitScope.ThisHost"/> when several hosts share one database,
    /// so a row another host stored and abandoned does not hold the reset until its timeout.
    /// </summary>
    public StorageWaitScope StorageWait { get; set; }
}
