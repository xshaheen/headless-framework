// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Jobs;

/// <summary>
/// One policy compiled with every policy it references, ready to judge instants. Immutable.
/// </summary>
/// <remarks>
/// Admission only changes at a window edge, a local midnight, or a zone offset change of some policy in the graph, so
/// the search for the next admitted instant visits those and nothing between them.
/// </remarks>
internal sealed class ScheduleCalendar
{
    /// <summary>How far ahead the search for an admitted instant goes before the calendar counts as never open.</summary>
    public static readonly TimeSpan Horizon = TimeSpan.FromDays(1461);

    private readonly Node _root;
    private readonly Node[] _nodes;

    private ScheduleCalendar(string name, long version, Node root, Node[] nodes)
    {
        PolicyName = name;
        Version = version;
        _root = root;
        _nodes = nodes;
    }

    public string PolicyName { get; }

    public long Version { get; }

    /// <summary>Every zone the graph reads, which the cron evaluation fingerprint covers.</summary>
    public IEnumerable<TimeZoneInfo> Zones => _nodes.Select(static node => node.Zone).Distinct();

    /// <summary>Compiles <paramref name="name"/> from <paramref name="policies"/>.</summary>
    /// <exception cref="JobSchedulePolicyNotFoundException">The policy or one it references is missing.</exception>
    /// <exception cref="ArgumentException">
    /// The references form a cycle, or a time zone does not resolve on this host.
    /// </exception>
    public static ScheduleCalendar Compile(string name, IReadOnlyDictionary<string, SchedulePolicy> policies)
    {
        var compiled = new Dictionary<string, Node?>(StringComparer.Ordinal);
        var root = _Compile(name, policies, compiled);

        return new ScheduleCalendar(name, policies[name].Version, root, [.. compiled.Values.Select(n => n!)]);
    }

    public bool IsAdmitted(DateTimeOffset at) => _ExclusionReason(_root, at.UtcDateTime) is null;

    /// <summary>Why <paramref name="at"/> is excluded, or <see langword="null"/> when it is admitted.</summary>
    public string? ExclusionReason(DateTimeOffset at) => _ExclusionReason(_root, at.UtcDateTime);

    /// <summary>
    /// The earliest admitted instant at or after <paramref name="at"/>, or <see langword="null"/> when none comes
    /// within <see cref="Horizon"/>.
    /// </summary>
    public DateTimeOffset? NextAdmitted(DateTimeOffset at)
    {
        var cursor = at.UtcDateTime;
        var limit = cursor.SafeAdd(Horizon);

        while (_ExclusionReason(_root, cursor) is not null)
        {
            var next = _NextBoundary(cursor);

            if (next <= cursor || next > limit)
            {
                return null;
            }

            cursor = next;
        }

        return new DateTimeOffset(cursor, TimeSpan.Zero);
    }

    private static Node _Compile(
        string name,
        IReadOnlyDictionary<string, SchedulePolicy> policies,
        Dictionary<string, Node?> compiled
    )
    {
        if (compiled.TryGetValue(name, out var existing))
        {
            return existing
                ?? throw new ArgumentException(
                    $"Schedule policy '{name}' takes part in a reference cycle.",
                    nameof(policies)
                );
        }

        if (!policies.TryGetValue(name, out var policy))
        {
            throw new JobSchedulePolicyNotFoundException(name);
        }

        compiled[name] = null;

        var node = new Node(
            policy.Name,
            CronTimeZoneResolver.Resolve(policy.TimeZoneId, TimeZoneInfo.Utc),
            [.. policy.AllowedDaysOfWeek],
            [.. policy.TimeWindows],
            [.. policy.ExcludedDates, .. policy.ProvidedExcludedDates],
            [.. policy.ExcludedAnnualDates.Select(static date => (date.Month, date.Day))],
            [.. policy.RequiredPolicyNames.Select(x => _Compile(x, policies, compiled))],
            [.. policy.ExcludedPolicyNames.Select(x => _Compile(x, policies, compiled))]
        );

        compiled[name] = node;

        return node;
    }

    private static string? _ExclusionReason(Node node, DateTime utc)
    {
        var local = utc.SafeAdd(CronZoneTransition.OffsetAt(node.Zone, utc));
        var date = DateOnly.FromDateTime(local);

        if (node.Days.Count != 0 && !node.Days.Contains(local.DayOfWeek))
        {
            return $"{local.DayOfWeek} is not an allowed weekday of '{node.Name}'";
        }

        if (node.Dates.Contains(date) || node.AnnualDates.Contains((date.Month, date.Day)))
        {
            return string.Create(
                CultureInfo.InvariantCulture,
                $"{date:yyyy-MM-dd} is an excluded date of '{node.Name}'"
            );
        }

        if (node.Windows.Length != 0 && !_InWindow(node.Windows, TimeOnly.FromDateTime(local)))
        {
            return string.Create(
                CultureInfo.InvariantCulture,
                $"{local:HH:mm} is outside the time windows of '{node.Name}'"
            );
        }

        foreach (var required in node.Required)
        {
            if (_ExclusionReason(required, utc) is { } reason)
            {
                return reason;
            }
        }

        foreach (var excluded in node.Excluded)
        {
            if (_ExclusionReason(excluded, utc) is null)
            {
                return $"'{node.Name}' excludes the times '{excluded.Name}' allows";
            }
        }

        return null;
    }

    private static bool _InWindow(ScheduleTimeWindow[] windows, TimeOnly time)
    {
        foreach (var (start, end) in windows)
        {
            var inside = start < end ? time >= start && time < end : time >= start || time < end;

            if (inside)
            {
                return true;
            }
        }

        return false;
    }

    // The first instant after the cursor at which any policy of the graph may answer differently.
    private DateTime _NextBoundary(DateTime cursor)
    {
        var best = DateTime.MaxValue;

        foreach (var node in _nodes)
        {
            var local = cursor.SafeAdd(CronZoneTransition.OffsetAt(node.Zone, cursor));

            // Yesterday through the day after tomorrow covers a midnight that a zone change moves across the cursor.
            for (var days = -1; days <= 2; days++)
            {
                var day = local.Date.SafeAdd(TimeSpan.FromDays(days));
                _Consider(node.Zone, day, cursor, ref best);

                foreach (var (start, end) in node.Windows)
                {
                    _Consider(node.Zone, day.SafeAdd(start.ToTimeSpan()), cursor, ref best);
                    _Consider(node.Zone, day.SafeAdd(end.ToTimeSpan()), cursor, ref best);
                }
            }
        }

        foreach (var node in _nodes)
        {
            if (CronZoneTransition.FindNext(node.Zone, cursor, best) is { } transition)
            {
                best = transition.InstantUtc;
            }
        }

        return best;
    }

    // A local time maps with the offsets on both sides of it, which yields both passes of a repeated hour. A skipped
    // local time needs no mapping of its own: the zone change that skips it is a boundary already.
    private static void _Consider(TimeZoneInfo zone, DateTime local, DateTime cursor, ref DateTime best)
    {
        var asUtc = DateTime.SpecifyKind(local, DateTimeKind.Utc);

        foreach (
            var side in (ReadOnlySpan<TimeSpan>)[-CronZoneTransition.SearchRadius, CronZoneTransition.SearchRadius]
        )
        {
            var offset = CronZoneTransition.OffsetAt(zone, asUtc.SafeAdd(side));
            var instant = asUtc.SafeAdd(-offset);

            if (instant > cursor && instant < best)
            {
                best = instant;
            }
        }
    }

    private sealed record Node(
        string Name,
        TimeZoneInfo Zone,
        HashSet<DayOfWeek> Days,
        ScheduleTimeWindow[] Windows,
        HashSet<DateOnly> Dates,
        HashSet<(int Month, int Day)> AnnualDates,
        Node[] Required,
        Node[] Excluded
    );
}
