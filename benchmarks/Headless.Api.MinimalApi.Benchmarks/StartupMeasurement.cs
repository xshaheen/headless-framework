// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics;
using System.Globalization;
using System.Text.Json;

namespace Headless.Api.MinimalApi.Benchmarks;

internal enum EndpointFamily
{
    Native,
    Helpers,
}

/// <summary>
/// Reports the CPU time of the first request on a host with 480 endpoints, when ASP.NET Core builds the routing graph
/// and every request delegate. It uses CPU time because elapsed time follows the machine's load, and one process per
/// run because a second host would reuse the first one's compiled code. The result is written in BenchmarkDotNet's
/// JSON shape, so <c>make bench-compare</c> reads it with the rest.
/// </summary>
internal static class StartupMeasurement
{
    public const string ChildArgument = "--startup-child";
    private const int _EndpointPairs = 240;
    private const int _Runs = 5;

    public static async Task RunChildAsync(EndpointFamily family)
    {
        var app = await BenchmarkHost
            .StartAsync(family is EndpointFamily.Native ? HostSetup.Native : HostSetup.Helpers, endpoints =>
            {
                for (var i = 0; i < _EndpointPairs; i++)
                {
                    var prefix = string.Create(CultureInfo.InvariantCulture, $"/orders{i}");

                    if (family is EndpointFamily.Native)
                    {
                        BenchmarkHost.MapNative(endpoints, prefix);
                    }
                    else
                    {
                        BenchmarkHost.MapHelpers(endpoints, prefix);
                    }
                }
            })
            .ConfigureAwait(false);

        await using (app.ConfigureAwait(false))
        {
            using var client = BenchmarkHost.Connect(app);
            using var process = Process.GetCurrentProcess();
            var before = process.TotalProcessorTime;
            client.Send(LoopbackClient.Get("/orders0/0197f0a4-7b9a-7c39-8f0e-3a6d5f1c2b4e", "identity"));
            process.Refresh();

            var elapsed = process.TotalProcessorTime - before;
            await Console
                .Out.WriteLineAsync(elapsed.TotalMilliseconds.ToString(CultureInfo.InvariantCulture))
                .ConfigureAwait(false);
        }
    }

    public static async Task RunAsync(string[] args)
    {
        var filter = _ValueOf(args, "--filter");

        if (filter is not (null or "*") && !filter.Contains("Startup", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var results = new Dictionary<EndpointFamily, List<double>>
        {
            [EndpointFamily.Native] = [],
            [EndpointFamily.Helpers] = [],
        };

        // Interleaved, so a slow minute on the machine lands on both families.
        for (var run = 0; run < _Runs; run++)
        {
            foreach (var (family, samples) in results)
            {
                samples.Add(await _MeasureAsync(family).ConfigureAwait(false));
            }
        }

        var benchmarks = new List<object>();

        foreach (var (family, samples) in results)
        {
            samples.Sort();
            var median = samples[_Runs / 2];
            await Console
                .Out.WriteLineAsync(
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"First request CPU, {_EndpointPairs * 2} endpoints, {family}: median {median:F0} ms ({samples[0]:F0} to {samples[^1]:F0})"
                    )
                )
                .ConfigureAwait(false);

            benchmarks.Add(
                new
                {
                    FullName = $"Headless.Api.MinimalApi.Benchmarks.Startup.FirstRequestCpu(Family: {family})",
                    Statistics = new { Mean = median * 1_000_000, StandardError = 0d },
                    Memory = new { BytesAllocatedPerOperation = 0 },
                }
            );
        }

        if (_ValueOf(args, "--artifacts") is { } artifacts)
        {
            Directory.CreateDirectory(artifacts);
            await File.WriteAllTextAsync(
                    Path.Combine(artifacts, "Startup-report.json"),
                    JsonSerializer.Serialize(new { Benchmarks = benchmarks })
                )
                .ConfigureAwait(false);
        }
    }

    private static async Task<double> _MeasureAsync(EndpointFamily family)
    {
        var start = new ProcessStartInfo(Environment.ProcessPath!)
        {
            RedirectStandardOutput = true,
            UseShellExecute = false,
        };

        // Under `dotnet <app>.dll` the process is the shared host, which needs the assembly path first.
        if (Path.GetFileNameWithoutExtension(Environment.ProcessPath) is "dotnet")
        {
            start.ArgumentList.Add(typeof(StartupMeasurement).Assembly.Location);
        }

        start.ArgumentList.Add(ChildArgument);
        start.ArgumentList.Add(family.ToString());

        using var process = Process.Start(start) ?? throw new InvalidOperationException("The child did not start.");
        var output = await process.StandardOutput.ReadToEndAsync().ConfigureAwait(false);
        await process.WaitForExitAsync().ConfigureAwait(false);

        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"The {family} startup run exited with {process.ExitCode}: {output}"
                )
            );
        }

        return double.Parse(output.AsSpan().Trim(), CultureInfo.InvariantCulture);
    }

    private static string? _ValueOf(string[] args, string name)
    {
        var index = Array.IndexOf(args, name);

        return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
    }
}
