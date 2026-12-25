// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.IO.Enumeration;
using Headless.Request.Benchmarks;

var servers = new BenchmarkServers();

await using (servers.ConfigureAwait(false))
{
    await servers.StartAsync().ConfigureAwait(false);
    var measurement = new RequestMeasurement(servers);

    if (args is ["--load", var path, var cache, var seconds])
    {
        await measurement
            .LoadAsync(
                Enum.Parse<CacheMode>(cache),
                path,
                TimeSpan.FromSeconds(int.Parse(seconds, CultureInfo.InvariantCulture))
            )
            .ConfigureAwait(false);

        return;
    }

    var filter = ValueOf("--filter") ?? "*";

    foreach (var mode in Enum.GetValues<CacheMode>())
    {
        await measurement
            .RunAsync(mode, name => FileSystemName.MatchesSimpleExpression(filter, name))
            .ConfigureAwait(false);
    }

    if (ValueOf("--artifacts") is { } artifacts)
    {
        await measurement.WriteAsync(artifacts).ConfigureAwait(false);
    }
}

string? ValueOf(string name)
{
    var index = Array.IndexOf(args, name);

    return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
}
