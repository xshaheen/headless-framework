// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Benchmarks;

namespace Headless.Workload.Benchmarks;

/// <summary>One measured scenario: what each operation cost the server, the process, and the caller.</summary>
/// <param name="latencies">Each operation's time from its first call to the end of its handler.</param>
internal sealed class ScenarioResult(
    string name,
    TimeSpan[] latencies,
    TimeSpan elapsed,
    long allocatedBytes,
    IReadOnlyList<StatementCost> statements
)
{
    private readonly double[] _milliseconds = [.. latencies.Select(latency => latency.TotalMilliseconds).Order()];

    private int Operations => _milliseconds.Length;

    public static string NameOf(WorkloadScenario scenario, BenchmarkEngine engine, int concurrency)
    {
        return string.Create(
            CultureInfo.InvariantCulture,
            $"Headless.Workload.Benchmarks.{scenario}(Provider: {engine}, Concurrency: {concurrency})"
        );
    }

    /// <summary>The result in BenchmarkDotNet's JSON shape, which <c>make bench-compare</c> reads.</summary>
    public object ToBenchmark()
    {
        var mean = _milliseconds.Average();
        var deviation = Math.Sqrt(_milliseconds.Sum(value => (value - mean) * (value - mean)) / Operations);

        return new
        {
            FullName = name,
            Statistics = new { Mean = mean * 1_000_000, StandardError = deviation / Math.Sqrt(Operations) * 1_000_000 },
            Memory = new { BytesAllocatedPerOperation = allocatedBytes / (double)Operations },
            Metrics = _Metrics()
                .Select(metric => new
                {
                    metric.Value,
                    Descriptor = new { Id = metric.Name, DisplayName = metric.Name },
                }),
        };
    }

    public void Print(TextWriter output)
    {
        output.WriteLine();
        output.WriteLine(name);

        foreach (
            var (metric, value) in _Metrics().Prepend(("Allocated KB", allocatedBytes / (double)Operations / 1024))
        )
        {
            output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"  {metric, -16} {value, 10:F2}"));
        }

        output.WriteLine("  per operation:  calls   pages/call  ms/call  statement");

        // Below one call in fifty operations a statement belongs to a background sweep, not to the operation.
        foreach (var cost in statements.Where(cost => cost.Calls >= Math.Max(1, Operations / 50)))
        {
            output.WriteLine(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"  {cost.Calls / (double)Operations, 21:F2} {cost.Reads / (double)cost.Calls, 12:F1} {cost.Milliseconds / cost.Calls, 8:F3}  {cost.Text[..Math.Min(cost.Text.Length, 170)]}"
                )
            );
        }
    }

    private IEnumerable<(string Name, double Value)> _Metrics()
    {
        yield return ("Statements", statements.Sum(cost => cost.Calls) / (double)Operations);
        yield return ("Page reads", statements.Sum(cost => cost.Reads) / (double)Operations);
        yield return ("Server ms", statements.Sum(cost => cost.Milliseconds) / Operations);
        yield return ("p50 ms", _milliseconds[Operations / 2]);
        yield return ("p99 ms", _milliseconds[Operations * 99 / 100]);
        yield return ("Ops/s", Operations / elapsed.TotalSeconds);
    }
}
