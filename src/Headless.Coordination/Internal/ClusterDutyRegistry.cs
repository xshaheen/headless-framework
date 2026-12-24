// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;

namespace Headless.Coordination;

/// <summary>
/// The duties this host declared and how long ago each last made progress. The membership heartbeat publishes these
/// ages and the duty election reads its own from here, so both share one singleton instead of depending on each other.
/// </summary>
/// <param name="timeProvider">
/// The registered app clock, the same one that stamps the cached liveness read, so ages and the read's age move
/// together.
/// </param>
internal sealed class ClusterDutyRegistry(TimeProvider timeProvider)
{
    private readonly ConcurrentDictionary<string, Registration> _duties = new(StringComparer.Ordinal);

    /// <summary>Adds a duty whose age starts at <paramref name="initialAge"/> and grows until its first progress.</summary>
    /// <exception cref="InvalidOperationException">A duty with this name is already registered.</exception>
    public Registration Add(string name, TimeSpan initialAge)
    {
        var registration = new Registration(name, timeProvider, initialAge);

        if (!_duties.TryAdd(name, registration))
        {
            throw ClusterDutyArguments.AlreadyDeclared(name);
        }

        return registration;
    }

    public void Remove(Registration registration)
    {
        _duties.TryRemove(new KeyValuePair<string, Registration>(registration.Name, registration));
    }

    /// <summary>The age of every registered duty, measured now.</summary>
    public IReadOnlyDictionary<string, TimeSpan> GetAges()
    {
        var ages = new Dictionary<string, TimeSpan>(StringComparer.Ordinal);

        foreach (var (name, registration) in _duties)
        {
            ages[name] = registration.Age;
        }

        return ages;
    }

    internal sealed class Registration(string name, TimeProvider timeProvider, TimeSpan initialAge)
    {
        private volatile Progress _progress = new(timeProvider.GetTimestamp(), initialAge);

        public string Name => name;

        public TimeSpan Age
        {
            get
            {
                var progress = _progress;

                return timeProvider.GetElapsedTime(progress.At) + progress.AgeAtStamp;
            }
        }

        public void RecordProgress()
        {
            _progress = new Progress(timeProvider.GetTimestamp(), TimeSpan.Zero);
        }

        // One immutable pair behind a volatile reference, so a reader never sees a new stamp with the old carried age.
        private sealed record Progress(long At, TimeSpan AgeAtStamp);
    }
}
