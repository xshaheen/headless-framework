// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Headless.Checks;
using NCrontab;

namespace Headless.Jobs;

internal sealed partial class CronScheduleCache(TimeZoneInfo timeZoneInfo)
{
    public TimeZoneInfo TimeZoneInfo { get; } = Argument.IsNotNull(timeZoneInfo);

    private const int _MaxScheduleCacheEntries = 4096;
    private const int _MaxCadenceVerdictEntries = 4096;

    private readonly ConcurrentDictionary<string, CrontabSchedule> _cache = new(StringComparer.Ordinal);
    private readonly Lock _cacheEvictionLock = new();

    private readonly ConcurrentDictionary<CadenceKey, bool> _cadenceVerdicts = new();
    private readonly Lock _cadenceEvictionLock = new();

    // Dispatch stamps a fingerprint on every advance, so this keeps that to a lookup instead of a SHA-256 per advance.
    // Keyed by the resolved instance, which the resolver hands out once per identifier, and never invalidated: .NET
    // caches a zone's rules for the process lifetime, so its fingerprint cannot change while this cache lives.
    private readonly ConcurrentDictionary<TimeZoneInfo, string> _fingerprints = new(ReferenceEqualityComparer.Instance);

    private static readonly CrontabSchedule.ParseOptions _Opts = new() { IncludingSeconds = true };

    private static string _Normalize(string expr)
    {
        Argument.IsNotNull(expr);

        return ReplaceRegex.Replace(expr.Trim(), " ");
    }

    public CrontabSchedule Get(string expression)
    {
        Argument.IsNotNull(expression);

        // Key by the raw expression so normalization (Trim + regex replace) runs once per distinct expression
        // inside the factory, not on every evaluation — the scheduler's dispatch loop calls this per pending
        // instant at up to ~kHz cadence. Differently-spaced variants of one expression cache separately; they
        // parse to the same schedule, so only cache size is affected.
        if (_cache.TryGetValue(expression, out var cached))
        {
            return cached;
        }

        var parsed = CrontabSchedule.TryParse(_Normalize(expression), _Opts)!;

        lock (_cacheEvictionLock)
        {
            if (_cache.TryGetValue(expression, out cached))
            {
                return cached;
            }

            if (_cache.Count >= _MaxScheduleCacheEntries)
            {
                _cache.Clear();
            }

            return _cache.GetOrAdd(expression, parsed);
        }
    }

    public DateTimeOffset? GetNextOccurrenceOrDefault(string expression, DateTimeOffset after)
    {
        return GetNextOccurrenceOrDefault(expression, after, timeZoneId: null);
    }

    /// <summary>
    /// The earliest instant strictly after <paramref name="after"/> at which <paramref name="expression"/> fires in
    /// the zone <paramref name="timeZoneId"/> resolves to, or <see langword="null"/> when it never fires again.
    /// </summary>
    /// <remarks>
    /// The expression and the zone's rules define one set of UTC fire instants, and this returns its next member. The
    /// result is a pure function of the expression, the zone's rules, and the cursor, which is what lets every
    /// scheduling path walk a schedule one result at a time and agree on the instants.
    /// <list type="bullet">
    /// <item>
    /// A spring-forward gap: every occurrence whose local time does not exist fires shifted forward by the gap, and
    /// occurrences that land on the same instant fire once.
    /// </item>
    /// <item>
    /// A fall-back overlap: the first pass of a repeated local time always fires. The second pass fires only when the
    /// expression's cadence continues across the repeated window, meaning its occurrence offsets inside that window
    /// equal those in the window of the same length right before it or right after it. <c>0 */15 * * * *</c> fires on
    /// both passes; <c>0 30 1 * * *</c> fires once.
    /// </item>
    /// </list>
    /// The cursor stays in UTC throughout: one local time can name both passes of an overlap, so converting the cursor
    /// to local time would lose which pass it is in. The result always has offset zero.
    /// </remarks>
    public DateTimeOffset? GetNextOccurrenceOrDefault(string expression, DateTimeOffset after, string? timeZoneId)
    {
        // Get(...) already normalizes its argument, so passing the raw expression normalizes once instead of
        // twice (the regex replace + Trim ran an extra time on the already-normalized string).
        var parsed = Get(expression);

        if (parsed == null)
        {
            return null;
        }

        var timeZone = CronTimeZoneResolver.Resolve(timeZoneId, TimeZoneInfo);
        return _GetNextOccurrenceOrDefault(parsed, expression, timeZone, after, cacheCadenceVerdict: true);
    }

    // A calendar with a short window against a dense expression skips once per blackout, so this covers years of daily
    // blackouts and still ends the walk for a calendar the expression never lands in.
    private const int _MaxPolicySkips = 1000;

    /// <summary>
    /// The earliest instant strictly after <paramref name="after"/> at which <paramref name="expression"/> fires and
    /// <paramref name="calendar"/> admits, or <see langword="null"/> when none comes within the calendar's horizon.
    /// </summary>
    public DateTimeOffset? GetNextOccurrenceOrDefault(
        string expression,
        DateTimeOffset after,
        string? timeZoneId,
        ScheduleCalendar? calendar
    )
    {
        if (calendar is null)
        {
            return GetNextOccurrenceOrDefault(expression, after, timeZoneId);
        }

        var cursor = after;
        var limit = after.UtcDateTime.SafeAdd(ScheduleCalendar.Horizon);

        for (var skips = 0; skips <= _MaxPolicySkips; skips++)
        {
            if (GetNextOccurrenceOrDefault(expression, cursor, timeZoneId) is not { } tick)
            {
                return null;
            }

            if (calendar.IsAdmitted(tick))
            {
                return tick;
            }

            if (calendar.NextAdmitted(tick) is not { } open || open.UtcDateTime > limit)
            {
                return null;
            }

            // Jumping to the reopening makes one blackout cost one skip however many ticks it holds.
            var beforeOpen = open.AddTicks(-1);
            cursor = beforeOpen > tick ? beforeOpen : tick;
        }

        return null;
    }

    private DateTimeOffset? _GetNextOccurrenceOrDefault(
        CrontabSchedule parsed,
        string expression,
        TimeZoneInfo timeZone,
        DateTimeOffset after,
        bool cacheCadenceVerdict
    )
    {
        var cursor = after.UtcDateTime;
        var offset = CronZoneTransition.OffsetAt(timeZone, cursor);
        var candidate = _NextAtOffset(parsed, cursor, offset);

        // The hot path: no transition near the cursor or near the candidate, so the zone behaves like a fixed offset
        // between them. A transition further away cannot matter, because every local time it repeats or removes lies
        // strictly between the cursor's local time and the candidate's, where the expression has no occurrence.
        if (
            _OffsetUnchangedAround(timeZone, cursor, offset)
            && (candidate is not { } fast || _OffsetUnchangedAround(timeZone, fast, offset))
        )
        {
            return _AsInstant(candidate);
        }

        return _AsInstant(_NextAcrossTransitions(parsed, expression, timeZone, cursor, cacheCadenceVerdict));
    }

    private static DateTimeOffset? _AsInstant(DateTime? utc)
    {
        return utc is { } value ? new DateTimeOffset(value, TimeSpan.Zero) : null;
    }

    /// <summary>
    /// Previews a stored or draft schedule: the next <paramref name="count"/> fire instants strictly after
    /// <paramref name="fromUtc"/> in the zone <paramref name="timeZoneId"/> resolves to, with a plain reading, or a
    /// validation message and no fires when the expression does not parse, the zone does not resolve on this host, or
    /// the expression never fires again.
    /// </summary>
    /// <remarks>
    /// Evaluates the locally parsed expression through the same transition rules as
    /// <see cref="GetNextOccurrenceOrDefault(string, DateTimeOffset, string?)"/> without inserting transient draft
    /// expressions into the schedule or cadence caches.
    /// </remarks>
    public CronSchedulePreview Preview(
        string expression,
        string? timeZoneId,
        DateTimeOffset fromUtc,
        int count,
        ScheduleCalendar? calendar = null
    )
    {
        Argument.IsNotNull(expression);
        Argument.IsPositive(count);

        var normalized = _Normalize(expression);
        string? parseError = null;
        var parsed = CrontabSchedule.TryParse<CrontabSchedule?>(
            normalized,
            _Opts,
            static schedule => schedule,
            provider =>
            {
                parseError = provider().Message;

                return null;
            }
        );

        if (parsed is null)
        {
            return CronSchedulePreview.Invalid(parseError ?? $"'{normalized}' is not a valid cron expression.");
        }

        var reading = CronExpressionReading.Describe(normalized);

        if (!CronTimeZoneResolver.TryResolve(timeZoneId, TimeZoneInfo, out var timeZone))
        {
            return CronSchedulePreview.Invalid($"The time zone '{timeZoneId}' is not known on this host.", reading);
        }

        var fires = new List<DateTimeOffset>(count);
        var skipped = new List<CronSkippedFire>();
        var cursor = fromUtc;
        var limit = fromUtc.UtcDateTime.SafeAdd(ScheduleCalendar.Horizon);
        var skips = 0;

        while (
            fires.Count < count
            && skips <= _MaxPolicySkips
            && _GetNextOccurrenceOrDefault(parsed, normalized, timeZone, cursor, cacheCadenceVerdict: false) is { } next
        )
        {
            cursor = next;

            if (calendar?.ExclusionReason(next) is not { } reason)
            {
                fires.Add(next);

                continue;
            }

            skips++;

            // One entry per blackout: the walk jumps to the reopening, past the other instants the blackout holds.
            if (skipped.Count < count)
            {
                skipped.Add(new CronSkippedFire(next, reason));
            }

            if (calendar.NextAdmitted(next) is not { } open || open.UtcDateTime > limit)
            {
                break;
            }

            if (open.AddTicks(-1) is var beforeOpen && beforeOpen > cursor)
            {
                cursor = beforeOpen;
            }
        }

        if (fires.Count != 0)
        {
            return new CronSchedulePreview(fires, reading, ValidationMessage: null)
            {
                Skipped = skipped,
                ExcludedNowReason = calendar?.ExclusionReason(fromUtc),
            };
        }

        var message =
            skipped.Count == 0
                ? "The expression never fires again."
                : "The schedule policy admits none of the instants the expression fires at.";

        return CronSchedulePreview.Invalid(message, reading) with
        {
            Skipped = skipped,
            ExcludedNowReason = calendar?.ExclusionReason(fromUtc),
        };
    }

    private static bool _OffsetUnchangedAround(TimeZoneInfo timeZone, DateTime utc, TimeSpan offset)
    {
        var radius = CronZoneTransition.SearchRadius;

        return CronZoneTransition.OffsetAt(timeZone, utc.SafeAdd(-radius)) == offset
            && CronZoneTransition.OffsetAt(timeZone, utc.SafeAdd(radius)) == offset;
    }

    /// <summary>
    /// Evaluates one stretch of constant offset at a time, in UTC order, starting with the one holding the cursor.
    /// </summary>
    /// <remarks>
    /// Inside a stretch the members come from two ordered streams: the local enumeration mapped by the stretch's own
    /// offset, and, right after a gap, the local times the gap removed mapped by the offset before it. Each stream is
    /// monotone in UTC, so the earlier head is the next member even when a shifted occurrence lands after a later local
    /// one. A head at or past the next transition belongs to the next stretch, which is evaluated with its own offset,
    /// so a sparse schedule is mapped with the offset in effect on its own date.
    /// </remarks>
    private DateTime? _NextAcrossTransitions(
        CrontabSchedule schedule,
        string expression,
        TimeZoneInfo timeZone,
        DateTime cursor,
        bool cacheCadenceVerdict
    )
    {
        var lower = cursor;
        var stretch = cursor;
        var offset = CronZoneTransition.OffsetAt(timeZone, cursor);
        var previous = CronZoneTransition.FindPrevious(timeZone, cursor);

        while (true)
        {
            if (
                _NextInStretch(schedule, expression, timeZone, lower, offset, previous, cacheCadenceVerdict)
                is not { } next
            )
            {
                return null;
            }

            if (CronZoneTransition.FindNext(timeZone, stretch, next) is not { } transition)
            {
                return next;
            }

            // The transition that ends this stretch is the one that opens the next, so it is not searched for again.
            previous = transition;
            offset = transition.OffsetAfter;
            stretch = transition.InstantUtc;
            lower = transition.InstantUtc.AddTicks(-1);
        }
    }

    /// <summary>
    /// The earliest member strictly after <paramref name="lower"/> in a stretch at <paramref name="offset"/> that
    /// <paramref name="previous"/> opens, before checking whether a later transition ends the stretch first.
    /// </summary>
    private DateTime? _NextInStretch(
        CrontabSchedule schedule,
        string expression,
        TimeZoneInfo timeZone,
        DateTime lower,
        TimeSpan offset,
        CronZoneTransition? previous,
        bool cacheCadenceVerdict
    )
    {
        var from = lower;
        DateTime? shifted = null;

        if (previous is { IsGap: true } gap)
        {
            // A local time the gap removed keeps the offset before the gap, which moves it forward by the gap.
            if (
                _NextAtOffset(schedule, lower, gap.OffsetBefore) is { } removed
                && removed.SafeAdd(gap.OffsetBefore) < gap.LocalAfter
            )
            {
                shifted = removed;
            }
        }
        else if (
            previous is { } overlap
            && !_ContinuesCadence(schedule, expression, timeZone, overlap, cacheCadenceVerdict)
        )
        {
            // The second passes are the instants [T, T + D); a schedule whose cadence breaks there skips them.
            var secondPassEnd = overlap.InstantUtc + (overlap.OffsetBefore - overlap.OffsetAfter);

            if (from < secondPassEnd)
            {
                from = secondPassEnd.AddTicks(-1);
            }
        }

        var mapped = _NextAtOffset(schedule, from, offset);

        return shifted is null || (mapped is { } m && m < shifted) ? mapped : shifted;
    }

    /// <summary>
    /// The first occurrence strictly after <paramref name="lowerUtc"/> with every local time mapped by the single
    /// <paramref name="offset"/>, or <see langword="null"/> when the expression has none.
    /// </summary>
    private static DateTime? _NextAtOffset(CrontabSchedule schedule, DateTime lowerUtc, TimeSpan offset)
    {
        var local = DateTime.SpecifyKind(lowerUtc.SafeAdd(offset), DateTimeKind.Unspecified);
        var next = schedule.GetNextOccurrence(local);

        if (_HasNoFutureOccurrence(next))
        {
            return null;
        }

        return DateTime.SpecifyKind(next.SafeAdd(-offset), DateTimeKind.Utc);
    }

    // The verdict depends only on the expression and the transition, and a seconds-field expression enumerates
    // thousands of local occurrences to reach it, so it is computed once per transition rather than per call.
    private bool _ContinuesCadence(
        CrontabSchedule schedule,
        string expression,
        TimeZoneInfo timeZone,
        CronZoneTransition overlap,
        bool cacheVerdict
    )
    {
        if (!cacheVerdict)
        {
            return _ComputeContinuesCadence(schedule, overlap);
        }

        var key = new CadenceKey(expression, timeZone.Id, overlap);
        if (_cadenceVerdicts.TryGetValue(key, out var cached))
        {
            return cached;
        }

        var verdict = _ComputeContinuesCadence(schedule, overlap);

        lock (_cadenceEvictionLock)
        {
            if (_cadenceVerdicts.TryGetValue(key, out cached))
            {
                return cached;
            }

            if (_cadenceVerdicts.Count >= _MaxCadenceVerdictEntries)
            {
                _cadenceVerdicts.Clear();
            }

            return _cadenceVerdicts.GetOrAdd(key, verdict);
        }
    }

    private static bool _ComputeContinuesCadence(CrontabSchedule schedule, CronZoneTransition overlap)
    {
        // Measured on local wall-clock occurrences only: the neighbouring windows are never mapped to UTC, so
        // one that crosses another transition needs no special case.
        var repeatedStart = overlap.LocalAfter;
        var length = overlap.OffsetBefore - overlap.OffsetAfter;

        return _SameOffsets(schedule, repeatedStart, repeatedStart - length, length)
            || _SameOffsets(schedule, repeatedStart, repeatedStart + length, length);
    }

    // Whether the occurrences in [first, first + length) sit at the same offsets from their window's start as those in
    // [second, second + length), compared at the cron expression's one-second resolution.
    private static bool _SameOffsets(CrontabSchedule schedule, DateTime first, DateTime second, TimeSpan length)
    {
        using var firstOccurrences = schedule.GetNextOccurrences(first.AddTicks(-1), first + length).GetEnumerator();
        using var secondOccurrences = schedule.GetNextOccurrences(second.AddTicks(-1), second + length).GetEnumerator();

        while (true)
        {
            var hasFirst = firstOccurrences.MoveNext();

            if (hasFirst != secondOccurrences.MoveNext())
            {
                return false;
            }

            if (!hasFirst)
            {
                return true;
            }

            if (firstOccurrences.Current - first != secondOccurrences.Current - second)
            {
                return false;
            }
        }
    }

    // NCrontab reports "no future occurrence" (e.g. `0 0 0 30 2 *`, Feb 30) by returning DateTime.MaxValue-era
    // values, NOT null or an error — without this guard such expressions were accepted as valid recurring jobs
    // and a permanently pending year-9999 occurrence row was materialized and re-leased forever. No legitimate
    // schedule computes a next occurrence in year 9999, and the sentinel is not timezone-stable, so detect it
    // before conversion.
    private static bool _HasNoFutureOccurrence(DateTime nextOccurrence)
    {
        return nextOccurrence.Year >= 9999;
    }

    /// <summary>
    /// Walks the schedule forward from <paramref name="reconciledThrough"/> to decide what it owes as of
    /// <paramref name="storeNow"/>, and whether that backlog is a misfire.
    /// </summary>
    /// <remarks>
    /// Evaluation goes through <see cref="GetNextOccurrenceOrDefault(string, DateTimeOffset, string?)"/> so the DST gap and
    /// overlap rules are applied exactly once, here as on the dispatch path. Re-deriving them would let a definition's
    /// backlog disagree with its own projection across a transition.
    /// <para>
    /// A paused span needs no special case: pause suspends selection and resume rebases the watermark to the resume
    /// instant, so the paused interval is never between the watermark and now and cannot produce a pending instant.
    /// </para>
    /// <para>
    /// The recovery decision is settled by the second pending instant at the latest, so the walk continues past that
    /// point purely to report a count. Both instants it returns stay exact regardless of saturation, because the walk
    /// visits them in order.
    /// </para>
    /// </remarks>
    public CronPendingEvaluation EvaluatePending(
        string expression,
        string? timeZoneId,
        DateTimeOffset reconciledThrough,
        DateTimeOffset storeNow,
        int graceSeconds,
        int evaluationCeiling = JobsRecoveryDefaults.EvaluationCeiling,
        ScheduleCalendar? calendar = null
    )
    {
        var ceiling = evaluationCeiling > 0 ? evaluationCeiling : JobsRecoveryDefaults.EvaluationCeiling;

        Argument.IsPositiveOrZero(graceSeconds);
        var grace = graceSeconds == 0 ? JobsRecoveryDefaults.MissedRunGraceSeconds : graceSeconds;

        DateTimeOffset? earliest = null;
        DateTimeOffset? latest = null;
        var count = 0;
        var cursor = reconciledThrough;

        // Deferred to the SECOND pending instant. The ordinary tick — one due instant, no backlog — is by far the
        // hottest caller and never reads PendingInstants: it is consumed only by the coalesce walk on the recovery
        // path. Allocating a list per tick to hold a single element nobody looks at is pure waste, so the single-instant
        // case materializes one array at return instead, and only when the result is actually a recovery.
        List<DateTimeOffset>? instants = null;

        // The instant that ended the walk, whether by falling past storeNow or by exhausting the expression. Both
        // the saturation probe and the caller's next projection want exactly this value, and all three used to compute
        // it separately.
        DateTimeOffset? nextAfterPending;

        while (true)
        {
            var next = GetNextOccurrenceOrDefault(expression, cursor, timeZoneId, calendar);

            if (next is null || next.Value > storeNow)
            {
                nextAfterPending = next;

                break;
            }

            if (count == 1)
            {
                instants = [earliest!.Value];
            }

            earliest ??= next.Value;
            latest = next.Value;
            cursor = next.Value;
            instants?.Add(next.Value);
            count++;

            if (count == ceiling)
            {
                // Ceiling reached rather than exhausted: probe once past the last pending instant so saturation and the
                // caller's projection share the single evaluation.
                nextAfterPending = GetNextOccurrenceOrDefault(expression, cursor, timeZoneId, calendar);

                break;
            }
        }

        if (earliest is not { } earliestPending)
        {
            return CronPendingEvaluation.None;
        }

        // Saturated only when the walk stopped at the ceiling AND another pending instant exists past it, so a backlog
        // that lands exactly on the ceiling still reports an exact count.
        var saturated = count == ceiling && nextAfterPending is { } beyond && beyond <= storeNow;

        var isRecovery = count > 1 || earliestPending < storeNow.AddSeconds(-grace);

        return new CronPendingEvaluation
        {
            EarliestPendingAt = earliest,
            LatestPendingAt = latest,
            PendingCount = count,
            CountSaturated = saturated,
            // Only the recovery path reads this. A non-recovery single instant hands back the shared empty array rather
            // than allocating for a caller that will not look.
            PendingInstants = instants ?? (isRecovery ? [earliestPending] : []),
            IsRecovery = isRecovery,
            NextAfterPendingAt = nextAfterPending,
        };
    }

    /// <summary>
    /// The fingerprint of the rules this cache would currently evaluate <paramref name="timeZoneId"/> under. A
    /// definition whose persisted fingerprint differs was positioned under rules that have since changed.
    /// </summary>
    /// <remarks>
    /// Resolved through the same <c>CronTimeZoneResolver</c> the evaluation path uses, so the fingerprint describes the
    /// zone actually applied — including the scheduler-wide fallback when the definition names none — rather than the
    /// identifier stored on the row.
    /// </remarks>
    public string ComputeEvaluationFingerprint(string? timeZoneId, ScheduleCalendar? calendar = null)
    {
        return _Fingerprint(CronTimeZoneResolver.Resolve(timeZoneId, TimeZoneInfo), calendar);
    }

    /// <summary>
    /// Whether THIS HOST can evaluate a definition in <paramref name="timeZoneId"/> at all. Every evaluation entry
    /// point resolves the zone first, so a <see langword="false"/> here means the whole definition is inert on this
    /// node — including <see cref="EvaluatePending"/> and every
    /// <see cref="GetNextOccurrenceOrDefault(string, DateTimeOffset, string?)"/> overload.
    /// </summary>
    /// <remarks>
    /// This is a NODE-LOCAL fact, not a verdict on the definition: it says the running host's timezone database has no
    /// entry for the identifier, which a peer with current tzdata will disagree with. Callers use it to skip work they
    /// cannot do here rather than to record anything durable about the definition (#830).
    /// </remarks>
    public bool CanResolveTimeZone(string? timeZoneId)
    {
        return CronTimeZoneResolver.TryResolve(timeZoneId, TimeZoneInfo, out _);
    }

    /// <summary>
    /// <see cref="ComputeEvaluationFingerprint"/> for a zone this host may not have: returns <see langword="false"/>
    /// instead of throwing when <paramref name="timeZoneId"/> does not resolve here.
    /// </summary>
    public bool TryComputeEvaluationFingerprint(
        string? timeZoneId,
        [NotNullWhen(true)] out string? fingerprint,
        ScheduleCalendar? calendar = null
    )
    {
        if (!CronTimeZoneResolver.TryResolve(timeZoneId, TimeZoneInfo, out var timeZone))
        {
            fingerprint = null;

            return false;
        }

        fingerprint = _Fingerprint(timeZone, calendar);

        return true;
    }

    // A definition whose policy reads no zone but its own keeps the plain zone fingerprint, so attaching such a policy
    // rebases nothing by itself.
    private string _Fingerprint(TimeZoneInfo timeZone, ScheduleCalendar? calendar)
    {
        var own = _Fingerprint(timeZone);
        var others = calendar
            ?.Zones.Where(zone => !string.Equals(zone.Id, timeZone.Id, StringComparison.Ordinal))
            .OrderBy(static zone => zone.Id, StringComparer.Ordinal)
            .Select(_Fingerprint)
            .ToArray();

        return others is null or []
            ? own
            : Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes(own + string.Concat(others))));
    }

    private string _Fingerprint(TimeZoneInfo timeZone)
    {
        return _fingerprints.GetOrAdd(timeZone, static zone => CronEvaluationFingerprint.Compute(zone));
    }

    internal int CadenceVerdictCount => _cadenceVerdicts.Count;

    public bool Invalidate(string expression)
    {
        // Remove both the raw key (post-change cache layout) and the normalized key (pre-change entries), so
        // invalidation also clears anything cached before the keying change within a running process.
        var removed = _cache.TryRemove(expression, out _);
        return _cache.TryRemove(_Normalize(expression), out _) || removed;
    }

    private readonly record struct CadenceKey(string Expression, string TimeZoneId, CronZoneTransition Transition);

    [GeneratedRegex(@"\s+", RegexOptions.None, matchTimeoutMilliseconds: Timeout.Infinite)]
    private static partial Regex ReplaceRegex { get; }
}
