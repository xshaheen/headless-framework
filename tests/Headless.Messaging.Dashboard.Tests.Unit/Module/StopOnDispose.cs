// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Tests.Module;

/// <summary>
/// Signals a test host's stop when its container is disposed, because the tests dispose their apps without stopping
/// them. A stored message whose send fails while the container goes away waits for its next retry, and only the stop
/// signal ends that wait: the retry delay and messaging's shutdown timeout both run on the test's fake clock, which
/// nobody advances anymore.
/// </summary>
internal sealed class StopOnDispose(IHostApplicationLifetime lifetime) : IDisposable
{
    /// <summary>Creates the started <paramref name="app"/>'s instance last, so the container disposes it first.</summary>
    public static void Attach(IHost app)
    {
        app.Services.GetRequiredService<StopOnDispose>();
    }

    public void Dispose()
    {
        lifetime.StopApplication();
    }
}
