// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.IO.Enumeration;

namespace Headless.Workload.Benchmarks;

/// <summary>
/// The run's options. The first four are the ones <c>make bench</c> and <c>make bench-compare</c> pass to every
/// benchmark project; the rest are this project's own.
/// </summary>
internal sealed class WorkloadRunOptions
{
    private readonly string _filter;

    private WorkloadRunOptions(Dictionary<string, string> values)
    {
        _filter = values.GetValueOrDefault("--filter", "*");
        Artifacts = values.GetValueOrDefault("--artifacts");
        // The default job of `make bench` favors a run an agent can wait on.
        var isShort = string.Equals(values.GetValueOrDefault("--job"), "short", StringComparison.OrdinalIgnoreCase);
        Operations = _Number("--operations", isShort ? 300 : 3_000);
        HistoryRows = _Number("--history", 200_000);
        Concurrency = _Number("--concurrency", 1);
        SetupSql = values.GetValueOrDefault("--setup-sql");

        int _Number(string name, int fallback) =>
            values.TryGetValue(name, out var text) ? int.Parse(text, CultureInfo.InvariantCulture) : fallback;
    }

    public string? Artifacts { get; }

    public int Operations { get; }

    /// <summary>The finished rows each table holds before the measured pass.</summary>
    public int HistoryRows { get; }

    /// <summary>The operations started at once, and the messages the consumer handles at once.</summary>
    public int Concurrency { get; }

    /// <summary>
    /// SQL run after the history load, to price a schema change (an index dropped or added) before writing it, or to
    /// plant a slowdown and check that the run shows it.
    /// </summary>
    public string? SetupSql { get; }

    public static WorkloadRunOptions Parse(string[] args)
    {
        if (
            args.Length % 2 != 0
            || args.Where((_, index) => index % 2 == 0).Any(name => !name.StartsWith("--", StringComparison.Ordinal))
        )
        {
            throw new ArgumentException("Pass options as '--name value' pairs.", nameof(args));
        }

        return new(args.Chunk(2).ToDictionary(pair => pair[0], pair => pair[1], StringComparer.Ordinal));
    }

    public bool Includes(string fullName) => FileSystemName.MatchesSimpleExpression(_filter, fullName);
}
