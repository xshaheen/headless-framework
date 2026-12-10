// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Coordination;

/// <summary>
/// One host's declaration of a maintenance duty, from <see cref="IClusterDutyElection.Declare"/>. Disposing it
/// withdraws the host from the duty.
/// </summary>
[PublicAPI]
public interface IClusterDuty : IDisposable
{
    /// <summary>The declared duty name.</summary>
    string Name { get; }

    /// <summary>
    /// Returns whether this host should run the duty now. Ask it once per run, after any local schedule check, and run
    /// the duty only on <see langword="true"/>.
    /// </summary>
    /// <returns><see langword="true"/> when this host holds the duty or is taking it over; otherwise <see langword="false"/>.</returns>
    /// <exception cref="ObjectDisposedException">The handle is disposed.</exception>
    bool ShouldRun();

    /// <summary>
    /// Records that the duty made progress: call it after each run, or each batch of a long run, that returned. Skip it
    /// when the run threw, so a host whose duty keeps failing reads as stalled and another host takes the duty over.
    /// </summary>
    void RecordProgress();
}
