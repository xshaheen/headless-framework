// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Messaging.ClaimCheck;

/// <summary>Configures the built-in pass that deletes claimed bodies older than the retention.</summary>
[PublicAPI]
public sealed class ClaimCheckCleanupOptions
{
    /// <summary>
    /// Gets or sets a value indicating whether this host runs the cleanup pass. Defaults to <see langword="true"/>. Set
    /// it to <see langword="false"/> when a lifecycle rule on the <c>headless-claim-check/</c> prefix deletes old
    /// bodies instead; the retention is still checked at startup.
    /// </summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Gets or sets how often the pass runs. Defaults to one hour, because each pass lists the prefix and a listing is
    /// a billed call on most object stores. One host of the cluster runs each pass.
    /// </summary>
    public TimeSpan Interval { get; set; } = TimeSpan.FromHours(1);
}
