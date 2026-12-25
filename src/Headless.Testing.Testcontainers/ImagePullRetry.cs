// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Docker.DotNet;
using Headless.Threading;

namespace Headless.Testing.Testcontainers;

/// <summary>Starts a container again when its image was not downloaded.</summary>
/// <remarks>
/// Docker answers a pull with success and reports a registry failure, such as a 502, inside that answer. Testcontainers
/// logs the message and goes on, so its own pull retries never run, and the start fails one step later, when Docker
/// cannot create the container without the image. The next start finds the image missing and pulls it again.
/// </remarks>
internal static class ImagePullRetry
{
    private const int _MaxStarts = 3;

    /// <summary>The wait before the second start; the wait before the third is twice as long.</summary>
    internal static readonly TimeSpan DefaultDelay = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Runs <paramref name="start"/>, and up to twice more while Docker reports the image missing. Any other failure, and
    /// the failure of the third start, surfaces as thrown.
    /// </summary>
    internal static async Task StartAsync(
        Func<CancellationToken, Task> start,
        TimeSpan delay,
        CancellationToken cancellationToken
    )
    {
        await TransientRetry
            .RunAsync(
                async token => await start(token).ConfigureAwait(false),
                static e => e is DockerImageNotFoundException,
                _MaxStarts,
                failedStart => delay * failedStart,
                TimeProvider.System,
                cancellationToken
            )
            .ConfigureAwait(false);
    }
}
