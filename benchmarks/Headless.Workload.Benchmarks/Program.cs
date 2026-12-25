// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using Headless.Benchmarks;
using Headless.Workload.Benchmarks;

var options = WorkloadRunOptions.Parse(args);
var results = new List<ScenarioResult>();

foreach (var engine in Enum.GetValues<BenchmarkEngine>())
{
    var scenarios = Enum.GetValues<WorkloadScenario>()
        .Where(scenario => options.Includes(ScenarioResult.NameOf(scenario, engine, options.Concurrency)))
        .ToArray();

    if (scenarios.Length != 0)
    {
        results.AddRange(await WorkloadRun.MeasureAsync(engine, scenarios, options).ConfigureAwait(false));
    }
}

if (results.Count == 0)
{
    await Console.Error.WriteLineAsync("No scenario matches --filter.").ConfigureAwait(false);

    return 2;
}

if (options.Artifacts is { } artifacts)
{
    Directory.CreateDirectory(artifacts);
    await File.WriteAllTextAsync(
            Path.Combine(artifacts, "Workload-report.json"),
            JsonSerializer.Serialize(new { Benchmarks = results.ConvertAll(result => result.ToBenchmark()) })
        )
        .ConfigureAwait(false);
}

return 0;
