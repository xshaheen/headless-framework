// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using Headless.Testing.Tests;

namespace Tests;

/// <summary>
/// Differential check of a provider against the in-memory model: generated histories run on both, step by step, and
/// any difference fails with the seed and a shrunk history that replays it.
/// </summary>
/// <remarks>
/// Replay one seed with <c>FENCING_ORACLE_SEED=&lt;seed&gt;</c>. <c>FENCING_ORACLE_SEEDS</c> sets how many seeds a run
/// checks (default 25), <c>FENCING_ORACLE_FIRST_SEED</c> the first one (default 1), and
/// <c>FENCING_ORACLE_REPORT</c> a file the grouped report is also written to. <c>FENCING_ORACLE_PRECISION</c> overrides
/// the provider's timestamp tolerance in ticks, to measure raw precision drift.
/// </remarks>
public abstract class FencingOracleTestsBase<TFixture>(TFixture fixture) : TestBase
    where TFixture : ILeasesFixture
{
    /// <summary>
    /// The tolerance, in ticks, within which a stored lease duration counts as the model's. Exact: call validation
    /// truncates every duration to whole microseconds, the finest resolution every provider stores.
    /// </summary>
    protected virtual long PrecisionTicks => 1;

    /// <summary>
    /// The real time waited before each operation that sets an expiry; longer than the coarsest database clock step
    /// measured (about 12 milliseconds on Azure SQL Edge), so two leases never share an expiry by accident.
    /// </summary>
    protected virtual TimeSpan ClockSpacing => TimeSpan.FromMilliseconds(20);

    protected TFixture Fixture { get; } = fixture;

    /// <summary>Checks every seed's history, with or without edge-case keys, and fails on any divergence.</summary>
    protected async Task CheckAsync(bool edgeKeys, string label)
    {
        using var model = new InMemoryLeasesFixture();

        var divergences = await FencingDifferentialOracle.CheckSeedsAsync(
            model,
            Fixture,
            OracleSeeds.Resolve(),
            length: 40,
            edgeKeys,
            new FencingOracleTolerance(OracleSeeds.PrecisionOverride ?? PrecisionTicks, ClockSpacing),
            AbortToken
        );

        var report = FencingDifferentialOracle.Report(divergences);
        OracleSeeds.WriteReport($"{GetType().Name}.{label}", report);

        divergences
            .Should()
            .BeEmpty(
                $"the provider must behave as the in-memory model; replay a seed with FENCING_ORACLE_SEED{Environment.NewLine}{report}"
            );
    }
}

/// <summary>
/// The oracle on every edge-case key: case, accent composition, control characters, surrogates, the longest value.
/// </summary>
/// <remarks>
/// A class of its own, beside <see cref="FencingOrdinaryKeyOracleTests{TFixture}" />, so a provider can put the two
/// checks in two collections: tests of one class run one after another, and each check is the longest test there.
/// </remarks>
public abstract class FencingOracleTests<TFixture>(TFixture fixture) : FencingOracleTestsBase<TFixture>(fixture)
    where TFixture : ILeasesFixture
{
    [Fact]
    public virtual Task should_match_the_in_memory_model_on_generated_histories()
    {
        return CheckAsync(edgeKeys: true, "edge");
    }
}

/// <summary>
/// The oracle on only the keys every provider can store, so a key-shape divergence cannot hide a behavioral one.
/// </summary>
public abstract class FencingOrdinaryKeyOracleTests<TFixture>(TFixture fixture)
    : FencingOracleTestsBase<TFixture>(fixture)
    where TFixture : ILeasesFixture
{
    [Fact]
    public virtual Task should_match_the_in_memory_model_on_ordinary_keys()
    {
        return CheckAsync(edgeKeys: false, "ordinary");
    }
}

/// <summary>Seed selection and report output for oracle runs, read from the environment.</summary>
public static class OracleSeeds
{
    public static IEnumerable<int> Resolve(int defaultCount = 25)
    {
        if (_Read("FENCING_ORACLE_SEED") is { } single)
        {
            return [single];
        }

        var first = _Read("FENCING_ORACLE_FIRST_SEED") ?? 1;
        var count = _Read("FENCING_ORACLE_SEEDS") ?? defaultCount;

        return Enumerable.Range(first, count);
    }

    /// <summary>A timestamp tolerance in ticks that replaces the provider's own, or <see langword="null" />.</summary>
    public static long? PrecisionOverride => _Read("FENCING_ORACLE_PRECISION");

    public static void WriteReport(string label, string report)
    {
        if (Environment.GetEnvironmentVariable("FENCING_ORACLE_REPORT") is not { Length: > 0 } path)
        {
            return;
        }

        File.AppendAllText(
            path,
            $"##### {label}{Environment.NewLine}{(report.Length == 0 ? "no divergence" + Environment.NewLine : report)}"
        );
    }

    private static int? _Read(string name)
    {
        return int.TryParse(
            Environment.GetEnvironmentVariable(name),
            NumberStyles.Integer,
            CultureInfo.InvariantCulture,
            out var value
        )
            ? value
            : null;
    }
}
