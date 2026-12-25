// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics;
using System.Text.Json;
using Headless.Caching;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;

namespace Headless.Request.Benchmarks;

/// <param name="Name">What the figure is called in the report.</param>
/// <param name="Path">The endpoint it calls.</param>
/// <param name="Baseline">The endpoint whose cost is not this component's own, or null for a whole request.</param>
internal sealed record Scenario(string Name, string Path, string? Baseline = Scenario.Authenticated)
{
    public const string Authenticated = "/authenticated";

    public static readonly Scenario[] Warm =
    [
        new("Anonymous", "/anonymous", Baseline: null),
        new("Authenticated", Authenticated, "/anonymous"),
        new("TwoPermissions", "/permissions"),
        new("Feature", "/feature"),
        new("Setting", "/setting"),
        new("CachedRead", "/cached"),
        new("SaveInUnitOfWork", "/save"),
        new("SaveWithPooledContext", "/save-pooled"),
        new("SaveWithoutUnit", "/save-without-unit"),
        new("SaveWithPlainEfCore", "/save-plain"),
        new("DistributedLock", "/locked"),
        new("IdempotencyKey", "/idempotent"),
        new("WholeRequest", "/order", Baseline: null),
    ];

    // The other components do not read the cache.
    public static readonly Scenario[] Cold =
    [
        new("TwoPermissions", "/permissions"),
        new("Feature", "/feature"),
        new("Setting", "/setting"),
        new("CachedRead", "/cached"),
        new("WholeRequest", "/order", Baseline: null),
    ];
}

internal sealed record Cost(
    double Bytes,
    double Nanoseconds,
    double StandardError,
    Dictionary<string, double> Sql,
    Dictionary<string, double> Redis
);

/// <summary>
/// Sends requests one at a time and reports what each cost. Allocated bytes and server calls repeat within about 1%
/// and are what to compare; the time follows the machine's load.
/// </summary>
internal sealed class RequestMeasurement(BenchmarkServers servers)
{
    private const int _WarmUp = 1500;
    private const int _Batches = 5;
    private const int _BatchSize = 200;
    private const int _Counted = 200;

    // A cold pass gives each request its own tenant and user, so nothing it reads was cached by an earlier one.
    private const int _ColdWarmUp = 300;
    public const int Tenants = _ColdWarmUp + (_Batches * _BatchSize);

    private static readonly string[] _Tokens = [.. Enumerable.Range(0, Tenants).Select(RequestHost.Token)];

    private int _nextKey;

    public Dictionary<string, Cost> Results { get; } = [with(StringComparer.Ordinal)];

    public async Task RunAsync(CacheMode mode, Func<string, bool> isSelected)
    {
        await using var app = await RequestHost.StartAsync(mode, servers, Tenants);
        using var client = new LoopbackClient(RequestHost.Port(app));

        foreach (var scenario in Scenario.Warm.Where(x => isSelected(_Name(mode, "Warm", x))))
        {
            _Send(client, _Requests(scenario.Path, _WarmUp));
            var batches = Enumerable
                .Range(0, _Batches)
                .Select(_ => _Measure(client, _Requests(scenario.Path, _BatchSize)))
                .ToList();
            var counted = _Requests(scenario.Path, _Counted);
            var (sql, redis) = await servers.CountAsync(() => _Send(client, counted));
            _Record(mode, "Warm", scenario, batches, sql, redis, _Counted);
        }

        foreach (var scenario in Scenario.Cold.Where(x => isSelected(_Name(mode, "Cold", x))))
        {
            var requests = _Tokens.Select(token => LoopbackClient.Post(scenario.Path, token)).ToArray();
            await _EmptyCachesAsync(app);
            _Send(client, requests[.._ColdWarmUp]);
            var batches = requests[_ColdWarmUp..].Chunk(_BatchSize).Select(batch => _Measure(client, batch)).ToList();
            await _EmptyCachesAsync(app);

            // One request puts back what every tenant shares.
            client.Send(requests[0]);
            var (sql, redis) = await servers.CountAsync(() => _Send(client, requests[1..(_Counted + 1)]));
            _Record(mode, "Cold", scenario, batches, sql, redis, _Counted);
        }
    }

    /// <summary>Repeats one request until stopped, for a profiler attached to this process.</summary>
    public async Task LoadAsync(CacheMode mode, string path, TimeSpan duration)
    {
        await using var app = await RequestHost.StartAsync(mode, servers, tenants: 1);
        using var client = new LoopbackClient(RequestHost.Port(app));
        _Send(client, _Requests(path, _WarmUp));
        await Console.Out.WriteLineAsync(string.Create(CultureInfo.InvariantCulture, $"READY {Environment.ProcessId}"));
        var request = _Requests(path, 1);
        var started = Stopwatch.GetTimestamp();

        while (Stopwatch.GetElapsedTime(started) < duration)
        {
            _Send(client, request);
        }
    }

    public async Task WriteAsync(string directory)
    {
        Directory.CreateDirectory(directory);
        var benchmarks = Results.Select(x => new
        {
            FullName = x.Key,
            Statistics = new { Mean = x.Value.Nanoseconds, x.Value.StandardError },
            Memory = new { BytesAllocatedPerOperation = Math.Round(x.Value.Bytes, MidpointRounding.ToEven) },
            Calls = new Dictionary<string, double>(StringComparer.Ordinal)
            {
                ["SQL statements"] = x.Value.Sql.Values.Sum(),
                ["Redis commands"] = x.Value.Redis.Values.Sum(),
            },
            x.Value.Sql,
            x.Value.Redis,
        });
        await File.WriteAllTextAsync(
            Path.Combine(directory, "Request-report.json"),
            JsonSerializer.Serialize(new { Benchmarks = benchmarks })
        );
    }

    private static string _Name(CacheMode mode, string state, Scenario scenario)
    {
        return $"Headless.Request.Benchmarks.{scenario.Name}(Cache: {mode}, State: {state})";
    }

    private async Task _EmptyCachesAsync(WebApplication app)
    {
        // FlushAsync is logical in Redis: it leaves dead entries that each cost an extra command to overwrite, while
        // the entries a real cold read misses have expired and are gone. So the server is emptied as well.
        await app.Services.GetRequiredService<ICache>().FlushAsync();
        await servers.FlushRedisAsync();
    }

    private byte[][] _Requests(string path, int count)
    {
        // Each idempotent request carries its own key: a repeated one would replay instead of running.
        return string.Equals(path, "/idempotent", StringComparison.Ordinal)
            ?
            [
                .. Enumerable
                    .Range(0, count)
                    .Select(_ =>
                        LoopbackClient.Post(
                            path,
                            _Tokens[0],
                            string.Create(CultureInfo.InvariantCulture, $"{_nextKey++:D12}")
                        )
                    ),
            ]
            :
            [
                .. Enumerable.Repeat(
                    LoopbackClient.Post(
                        path,
                        string.Equals(path, "/anonymous", StringComparison.Ordinal) ? null : _Tokens[0]
                    ),
                    count
                ),
            ];
    }

    private static void _Send(LoopbackClient client, byte[][] requests)
    {
        foreach (var request in requests)
        {
            client.Send(request);
        }
    }

    private static (double Bytes, double Nanoseconds) _Measure(LoopbackClient client, byte[][] requests)
    {
        var bytes = GC.GetTotalAllocatedBytes(precise: true);
        var started = Stopwatch.GetTimestamp();
        _Send(client, requests);
        var elapsed = Stopwatch.GetElapsedTime(started);

        return (
            (double)(GC.GetTotalAllocatedBytes(precise: true) - bytes) / requests.Length,
            elapsed.TotalNanoseconds / requests.Length
        );
    }

    private void _Record(
        CacheMode mode,
        string state,
        Scenario scenario,
        List<(double Bytes, double Nanoseconds)> batches,
        Dictionary<string, long> sql,
        Dictionary<string, long> redis,
        int requests
    )
    {
        var mean = batches.Average(x => x.Nanoseconds);
        var variance = batches.Sum(x => Math.Pow(x.Nanoseconds - mean, 2)) / (batches.Count - 1);
        var cost = new Cost(
            // The median: a timer or a pool that grows during one batch is not the request's cost.
            batches.Select(x => x.Bytes).Order().ElementAt(batches.Count / 2),
            mean,
            Math.Sqrt(variance / batches.Count),
            _PerRequest(sql, requests),
            _PerRequest(redis, requests)
        );
        Results[_Name(mode, state, scenario)] = cost;
        _Print(mode, state, scenario, cost);
    }

    private static Dictionary<string, double> _PerRequest(Dictionary<string, long> calls, int requests)
    {
        // A background timer's call lands on a few requests and is not part of any.
        return calls
            .Select(x => (x.Key, Value: Math.Round((double)x.Value / requests, 1, MidpointRounding.ToEven)))
            .Where(x => x.Value > 0)
            .ToDictionary(x => x.Key, x => x.Value, StringComparer.Ordinal);
    }

    private void _Print(CacheMode mode, string state, Scenario scenario, Cost cost)
    {
        var baselineName = scenario.Baseline is null
            ? null
            : Scenario.Warm.First(x => string.Equals(x.Path, scenario.Baseline, StringComparison.Ordinal));
        var baseline = baselineName is null ? null : Results.GetValueOrDefault(_Name(mode, "Warm", baselineName));
        var own = baseline is null
            ? ""
            : ((cost.Bytes - baseline.Bytes) / 1024).ToString("F1", CultureInfo.InvariantCulture);

        Console.WriteLine(
            string.Create(
                CultureInfo.InvariantCulture,
                $"{mode, -7}{state, -5}{scenario.Name, -20}{cost.Bytes / 1024, 8:F1} KB  own {own, 8} KB  sql {cost.Sql.Values.Sum(), 5:F1}  redis {cost.Redis.Values.Sum(), 5:F1}  {cost.Nanoseconds / 1e6, 7:F2} ms"
            )
        );
    }
}
