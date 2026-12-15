// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using Headless.Checks;

namespace Headless.Coordination;

/// <summary>
/// An <see cref="IClusterDutyElection"/> for a host without coordination: every duty runs on every host, and nothing
/// is published.
/// </summary>
/// <remarks>
/// Features that run maintenance duties register it as their fallback, and <c>AddHeadlessCoordination</c> replaces it
/// with the cluster-wide election. Use it directly for a duty whose store is local to this process, which no other
/// host can clean.
/// </remarks>
[PublicAPI]
public sealed class LocalClusterDutyElection : IClusterDutyElection
{
    private readonly ConcurrentDictionary<string, LocalDuty> _duties = new(StringComparer.Ordinal);

    /// <inheritdoc/>
    public IClusterDuty Declare(string name, TimeSpan interval)
    {
        ClusterDutyArguments.Validate(name, interval);

        var duty = new LocalDuty(this, name);

        if (!_duties.TryAdd(name, duty))
        {
            throw ClusterDutyArguments.AlreadyDeclared(name);
        }

        return duty;
    }

    private sealed class LocalDuty(LocalClusterDutyElection owner, string name) : IClusterDuty
    {
        private volatile bool _disposed;

        public string Name => name;

        public bool ShouldRun()
        {
            Ensure.NotDisposed(_disposed, this);

            return true;
        }

        public void RecordProgress() { }

        public void Dispose()
        {
            _disposed = true;
            owner._duties.TryRemove(new KeyValuePair<string, LocalDuty>(name, this));
        }
    }
}
