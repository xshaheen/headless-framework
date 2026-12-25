// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;

namespace Tests.Oracle;

/// <summary>
/// What a server crash must leave behind on a backend with a durable sequence: every resource is granted again once the
/// server is back, and always with a token above every one granted before the crash. The issuer rule of
/// <see cref="FencingVerdict"/> alone would pass a run in which no lock ever came back.
/// </summary>
/// <param name="Violations">The broken rules, empty when the locks came back as promised.</param>
/// <param name="HeldAtKill">How many leases workers held when the server was killed, over every kill.</param>
public sealed record ReacquireVerdict(IReadOnlyList<string> Violations, int HeldAtKill)
{
    /// <summary>Judges <paramref name="events"/>, a log in <see cref="FencingEvent.Sequence"/> order.</summary>
    public static ReacquireVerdict Evaluate(
        IReadOnlyList<FencingEvent> events,
        IReadOnlyList<string> resources,
        int expectedKills
    )
    {
        var violations = new List<string>();
        var kills = events.Where(entry => entry.Kind == FencingEventKind.ServerKilled).ToList();
        var restarts = events.Where(entry => entry.Kind == FencingEventKind.ServerRestarted).ToList();
        var held = 0;

        if (restarts.Count != expectedKills)
        {
            violations.Add(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"the server came back from {restarts.Count} of {expectedKills} planned kill(s) within the run"
                )
            );
        }

        for (var i = 0; i < restarts.Count; i++)
        {
            var killed = kills[i].Sequence;
            var until = i + 1 < kills.Count ? kills[i + 1].Sequence : long.MaxValue;
            held +=
                events.Count(entry => entry.Kind == FencingEventKind.Granted && entry.Sequence < killed)
                - events.Count(entry => entry.Kind == FencingEventKind.Released && entry.Sequence < killed);

            foreach (var resource in resources)
            {
                var grants = events
                    .Where(entry =>
                        entry.Kind == FencingEventKind.Granted
                        && string.Equals(entry.Resource, resource, StringComparison.Ordinal)
                    )
                    .ToList();
                var before = grants
                    .Where(grant => grant.Sequence < killed)
                    .Select(grant => grant.Token)
                    .DefaultIfEmpty()
                    .Max();
                var after = grants
                    .Where(grant => grant.Sequence > restarts[i].Sequence && grant.Sequence < until)
                    .ToList();

                if (before == 0)
                {
                    violations.Add($"{resource} was never granted before kill {_Number(i)}, so the kill took nothing");
                }

                if (after.Count == 0)
                {
                    violations.Add($"{resource} was not granted again after kill {_Number(i)}");
                }
                else if (after.MinBy(grant => grant.Token) is { } lowest && lowest.Token <= before)
                {
                    violations.Add(
                        string.Create(
                            CultureInfo.InvariantCulture,
                            $"{resource} was granted token {lowest.Token} after kill {i + 1}, not above {before} from before it (#{lowest.Sequence})"
                        )
                    );
                }
            }
        }

        if (restarts.Count > 0 && held == 0)
        {
            violations.Add("no lock was held at any kill, so no holder lost its session");
        }

        return new ReacquireVerdict(violations, held);
    }

    private static string _Number(int index) => (index + 1).ToString(CultureInfo.InvariantCulture);
}
