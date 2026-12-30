// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using Headless.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Tests.Hosting;

// The describe command writes to the process console, which every test in the assembly shares, so these tests run
// alone instead of beside tests whose hosts also log to the console.
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class HostConsoleCollection
{
    public const string Name = "Host console";
}

/// <summary>What one <c>RunHeadlessAsync</c> call wrote and returned.</summary>
internal sealed record HostConsoleRun(int ExitCode, string StandardOutput, string StandardError)
{
    /// <summary>
    /// Builds a host with the default application builder, its default logging providers included, and runs it with
    /// <paramref name="args" /> while the console streams point at in-memory writers. The streams are swapped before
    /// the host is built because a logging provider may capture the console writer when it is constructed.
    /// </summary>
    public static Task<HostConsoleRun> RunAsync(
        Action<HostApplicationBuilder> configure,
        string[] args,
        CancellationToken cancellationToken
    )
    {
        return _CaptureAsync(configure, host => host.RunHeadlessAsync(args, cancellationToken));
    }

    /// <summary>
    /// Starts the host first, then runs it, so <paramref name="whileWaiting" /> is called once the run is already
    /// waiting for the host to stop. A start that completes at once leaves nothing for the run to await before that wait.
    /// </summary>
    public static Task<HostConsoleRun> RunStartedAsync(
        Action<HostApplicationBuilder> configure,
        Action<IHost> whileWaiting,
        CancellationToken cancellationToken,
        CancellationToken runToken
    )
    {
        return _CaptureAsync(configure, async host =>
        {
            await host.StartAsync(cancellationToken);
            var run = new StartedHost(host).RunHeadlessAsync([], runToken);
            whileWaiting(host);

            return await run.Bounded();
        });
    }

    private static async Task<HostConsoleRun> _CaptureAsync(
        Action<HostApplicationBuilder> configure,
        Func<IHost, Task<int>> run
    )
    {
        var originalOut = Console.Out;
        var originalError = Console.Error;
        await using var stdout = new StringWriter();
        await using var stderr = new StringWriter();
        Console.SetOut(stdout);
        Console.SetError(stderr);

        try
        {
            var builder = Host.CreateApplicationBuilder();
            configure(builder);
            var host = builder.Build();

            var exitCode = await run(host);

            return new HostConsoleRun(exitCode, stdout.ToString(), stderr.ToString());
        }
        finally
        {
            Console.SetOut(originalOut);
            Console.SetError(originalError);
        }
    }

    public static Task<HostConsoleRun> DescribeAsync(
        Action<HostApplicationBuilder> configure,
        CancellationToken cancellationToken
    )
    {
        return RunAsync(configure, ["describe"], cancellationToken);
    }

    public static Task<HostConsoleRun> CheckAsync(
        Action<HostApplicationBuilder> configure,
        CancellationToken cancellationToken
    )
    {
        return RunAsync(configure, ["check"], cancellationToken);
    }

    public string[] StandardOutputLines() => StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries);

    public JsonDocument ParseStandardOutput() => JsonDocument.Parse(StandardOutput);
}

/// <summary>A host that is already running, so its start completes at once.</summary>
internal sealed class StartedHost(IHost host) : IHost, IAsyncDisposable
{
    public IServiceProvider Services => host.Services;

    public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken = default) => host.StopAsync(cancellationToken);

    public void Dispose() => host.Dispose();

    public ValueTask DisposeAsync() => ((IAsyncDisposable)host).DisposeAsync();
}

/// <summary>A section that writes a fixed section and records whether it ran.</summary>
internal sealed class StubSection(string sectionName, Action<Utf8JsonWriter>? write = null) : IHostManifestSection
{
    public string Name => sectionName;

    public int Calls { get; private set; }

    public void Write(Utf8JsonWriter writer)
    {
        Calls++;

        if (write is not null)
        {
            write(writer);

            return;
        }

        writer.WriteStartObject();
        writer.WriteString("name", sectionName);
        writer.WriteEndObject();
    }
}

internal static class HostConsoleServiceCollectionExtensions
{
    public static IServiceCollection AddStubSection(this IServiceCollection services, StubSection section)
    {
        // Not TryAddEnumerable: it collapses instances of one implementation type, and these tests register several.
        return services.AddSingleton<IHostManifestSection>(section);
    }
}
