// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using Docker.DotNet;
using DotNet.Testcontainers;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;
using DotNet.Testcontainers.Volumes;

namespace Headless.Testing.Testcontainers;

/// <summary>
/// Sharing of one long-lived server container per image across test processes, on by default. Each fixture still gets its own
/// database or virtual host on that server, so only the server process is shared.
/// </summary>
/// <remarks>
/// <para>
/// Sharing is on unless <see cref="Variable"/> is <c>"false"</c>. On, the fixture attaches to (or creates) the container
/// named <c>headless-testing-{kind}-{hash}</c> and leaves it running for the next run; the resource reaper never removes
/// it. Off, every fixture starts a fresh container
/// that the resource reaper removes after the run, which suits a host that must leave no container behind.
/// </para>
/// <para>
/// The container name is the cross-process lock: two processes that both find no shared container race to create it,
/// Docker refuses the second name with 409 Conflict, and the loser attaches to the winner's container.
/// </para>
/// <para>
/// Every process that uses a shared container first takes a lease on it: a Docker volume labelled
/// <see cref="LeaseLabel"/> with the container's name, which the resource reaper removes once the process ends. Docker
/// itself cannot tell whether a shared container still serves a run, so a cleanup that removes containers by
/// <see cref="Label"/> alone cuts every run attached to them. For concurrent cleanup, set
/// <c>HEADLESS_TESTCONTAINERS_LEASE_DIR</c> to an absolute local path and hold the server gate while checking leases
/// and removing the idle server.
/// </para>
/// </remarks>
public static class SharedTestContainers
{
    /// <summary>The environment variable that turns container sharing off when set to <c>"false"</c>.</summary>
    public const string Variable = "HEADLESS_TESTCONTAINERS_SHARED";

    /// <summary>The label every shared container carries, so a host can find and remove idle ones.</summary>
    public const string Label = "org.headless.testing.shared";

    /// <summary>
    /// The label of a lease: a Docker volume whose label value is the name of the shared container a live test process
    /// uses. A host cleanup removes a shared container only when no volume carries this label with the container's name.
    /// </summary>
    public const string LeaseLabel = "org.headless.testing.shared.lease";

    /// <summary>
    /// The label recording the host process ID that created a lease volume, so a host cleanup can detect and prune an
    /// orphaned lease volume left behind if both the test process and its resource reaper die.
    /// </summary>
    public const string LeasePidLabel = "org.headless.testing.shared.pid";

    // A loser of the create race finds the winner's container only once Docker lists it, which on a host that has
    // just pulled the image can take several seconds: about 23 s of backoff in total before giving up.
    private const int _MaxAttachAttempts = 16;
    private const int _MaxAttachDelayMilliseconds = 2_000;

    private static readonly SemaphoreSlim _LeaseGate = new(1, 1);
    private static readonly ConcurrentDictionary<string, IVolume> _Leases = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> _StartGates = new(StringComparer.Ordinal);
    private static bool _releaseOnExit;

    // Part of every shared container's name. Bump it whenever owner naming, locking, or the sweep changes, so a
    // checkout on the new protocol never shares a server with one still running the old, whose locks the new sweep
    // would not recognise.
    private static readonly string? _LeaseDirectory = Environment.GetEnvironmentVariable(
        "HEADLESS_TESTCONTAINERS_LEASE_DIR"
    );

    private static readonly string _ProtocolVersion = string.IsNullOrWhiteSpace(_LeaseDirectory)
        ? "v1"
        : "v2-"
            + Convert.ToHexStringLower(
                SHA256.HashData(Encoding.UTF8.GetBytes(Environment.MachineName + "\n" + _LeaseDirectory))
            );

    /// <summary>Gets whether this process shares server containers across fixtures and processes.</summary>
    public static bool IsEnabled { get; } =
        !string.Equals(Environment.GetEnvironmentVariable(Variable), "false", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Returns a unique per-fixture isolation prefix (<c>t-</c> plus 10 lowercase hex digits) compatible with
    /// <c>Headless:Prefix</c>, so fixtures sharing one server container keep their keys, streams, topics, queues, or
    /// buckets isolated without wiping the server.
    /// </summary>
    public static string NewIsolationPrefix()
    {
        return $"t-{Guid.NewGuid().ToString("N")[..10]}";
    }

    /// <summary>
    /// Throws <see cref="InvalidOperationException"/> when a shared-container fixture subclass overrides its
    /// private-container configuration hook: a shared server keeps one configuration for every run.
    /// </summary>
    internal static void ThrowIfSharedOverridesMethod(
        object fixture,
        Type baseType,
        string methodName,
        Type[] parameterTypes,
        string serverKind
    )
    {
        for (var type = fixture.GetType(); type is not null && type != baseType; type = type.BaseType)
        {
            if (
                type.GetMethod(
                    methodName,
                    BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly,
                    parameterTypes
                )
                is not null
            )
            {
                throw new InvalidOperationException(
                    $"{fixture.GetType().Name} overrides {methodName}, so it must also return false from ShareContainer: "
                        + $"a shared {serverKind} keeps one configuration for every run."
                );
            }
        }
    }

    /// <summary>
    /// Returns the deterministic container name for a shared server of <paramref name="kind"/> built from
    /// <paramref name="image"/> and <paramref name="settings"/>. A change to either gives a new name, so a run never
    /// attaches to a server configured differently.
    /// </summary>
    internal static string ContainerName(string kind, string image, string settings)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(_ProtocolVersion + "\n" + image + "\n" + settings));
        return $"headless-testing-{kind}-{Convert.ToHexStringLower(hash, 0, 6)}";
    }

    /// <summary>
    /// Marks <paramref name="builder"/> as the shared container <paramref name="name"/>: a fixed name, the sharing
    /// label, and reuse keyed by that name.
    /// </summary>
    internal static TBuilder AsShared<TBuilder, TContainer>(TBuilder builder, string name)
        where TBuilder : IContainerBuilder<TBuilder, TContainer, IContainerConfiguration>
        where TContainer : IContainer
    {
        // Reuse is banned for test code because the reaper never removes a reused container and a reused database
        // carries one run's rows into the next. This helper is the one exception: it runs only when the host opted in
        // (and so removes idle shared containers itself), and every fixture on the container works in a database or
        // virtual host of its own that it drops on dispose and that a later run sweeps if this process dies first.
#pragma warning disable RS0030
        return builder
            .WithName(name)
            .WithLabel(Label, "true")
            .WithLabel(Label + ".protocol", _ProtocolVersion)
            .WithReuse(_ => name);
#pragma warning restore RS0030
    }

    /// <summary>
    /// Starts the container <paramref name="build"/> returns, retrying with a fresh build when another process created
    /// the same shared container first. When <paramref name="sharedName"/> names a shared container, this process takes
    /// its lease first, so a host cleanup that honours leases never removes the container under this run. A private
    /// container (<paramref name="sharedName"/> is <see langword="null"/>) is disposed if start throws.
    /// </summary>
    internal static Task<TContainer> StartAsync<TContainer>(
        string? sharedName,
        Func<TContainer> build,
        CancellationToken cancellationToken
    )
        where TContainer : IContainer
    {
        return StartAsync(sharedName, build, postStart: null, cancellationToken);
    }

    /// <summary>
    /// Starts the container <paramref name="build"/> returns and runs <paramref name="postStart"/> before returning it.
    /// A private container (<paramref name="sharedName"/> is <see langword="null"/>) is disposed if start or
    /// <paramref name="postStart"/> throws.
    /// </summary>
    internal static async Task<TContainer> StartAsync<TContainer>(
        string? sharedName,
        Func<TContainer> build,
        Func<TContainer, CancellationToken, Task>? postStart,
        CancellationToken cancellationToken
    )
        where TContainer : IContainer
    {
        TContainer container;

        if (sharedName is null)
        {
            container = await _StartWithRetryAsync(disposeOnFailure: true, build, cancellationToken)
                .ConfigureAwait(false);
        }
        else
        {
            // Before the attach, not after: a cleanup that runs between the two would otherwise see no lease and
            // remove the container this process is about to use.
            await LeaseAsync(sharedName, cancellationToken).ConfigureAwait(false);

            container = await StartSharedAsync(sharedName, build, cancellationToken).ConfigureAwait(false);
        }

        if (postStart is null)
        {
            return container;
        }

        try
        {
            await postStart(container, cancellationToken).ConfigureAwait(false);
            return container;
        }
        catch when (sharedName is null)
        {
            await TryDisposeAsync(container).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Best-effort disposal of a private container on a failed initialization path without masking the primary error.
    /// </summary>
    internal static async Task TryDisposeAsync(IAsyncDisposable container)
    {
        try
        {
            await container.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception e)
        {
            // Best-effort cleanup on a failed start; never mask the primary initialization failure.
            await Console
                .Error.WriteLineAsync(
                    $"Could not dispose failed private test container: {e.GetBaseException().Message}"
                )
                .ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Disposes a fixture's ownership handle and, for private containers, its container once across concurrent or
    /// repeated calls. Concurrent callers await the in-flight disposal so the container stays available until ownership
    /// disposal finishes, private container disposal always runs even if ownership release throws, and both failures
    /// are combined in an <see cref="AggregateException"/> when both fail.
    /// </summary>
    internal static ValueTask DisposeOwnedContainerAsync<TOwnership>(
        ref Task? disposeTask,
        Func<TOwnership?> takeOwnership,
        bool shared,
        Func<TOwnership, ValueTask> releasePrivateOwnership,
        Func<IAsyncDisposable?> takeContainer
    )
        where TOwnership : class, IAsyncDisposable
    {
        var existing = Volatile.Read(ref disposeTask);

        if (existing is not null)
        {
            return existing.IsCompletedSuccessfully ? ValueTask.CompletedTask : new ValueTask(existing);
        }

        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        existing = Interlocked.CompareExchange(ref disposeTask, completion.Task, comparand: null);

        if (existing is not null)
        {
            return existing.IsCompletedSuccessfully ? ValueTask.CompletedTask : new ValueTask(existing);
        }

        return _DisposeOwnedContainerCoreAsync(
            completion,
            takeOwnership,
            shared,
            releasePrivateOwnership,
            takeContainer
        );
    }

    private static async ValueTask _DisposeOwnedContainerCoreAsync<TOwnership>(
        TaskCompletionSource completion,
        Func<TOwnership?> takeOwnership,
        bool shared,
        Func<TOwnership, ValueTask> releasePrivateOwnership,
        Func<IAsyncDisposable?> takeContainer
    )
        where TOwnership : class, IAsyncDisposable
    {
        try
        {
            Exception? ownershipFailure = null;
            Exception? containerFailure = null;

            var ownership = takeOwnership();

            if (ownership is not null)
            {
                if (shared)
                {
                    try
                    {
                        await ownership.DisposeAsync().ConfigureAwait(false);
                    }
                    finally
                    {
                        _ = takeContainer();
                    }

                    return;
                }

                try
                {
                    await releasePrivateOwnership(ownership).ConfigureAwait(false);
                }
#pragma warning disable CA1031 // Private container disposal still runs below; the failure is rethrown afterward.
                catch (Exception ex)
#pragma warning restore CA1031
                {
                    ownershipFailure = ex;
                }
            }

            var container = takeContainer();

            if (container is not null && !shared)
            {
                try
                {
                    await container.DisposeAsync().ConfigureAwait(false);
                }
#pragma warning disable CA1031 // Combined with ownershipFailure when both fail, or rethrown below.
                catch (Exception ex)
#pragma warning restore CA1031
                {
                    containerFailure = ex;
                }
            }

            if (ownershipFailure is not null && containerFailure is not null)
            {
                throw new AggregateException(ownershipFailure, containerFailure);
            }

            if (ownershipFailure is not null)
            {
                ExceptionDispatchInfo.Capture(ownershipFailure).Throw();
            }

            if (containerFailure is not null)
            {
                ExceptionDispatchInfo.Capture(containerFailure).Throw();
            }
        }
        finally
        {
            completion.TrySetResult();
        }
    }

    /// <summary>
    /// Starts the shared container <paramref name="sharedName"/> for one fixture at a time in this process. Every
    /// collection fixture of a test assembly initializes at once, so without the gate a cold host sees dozens of
    /// creates for one name: all but one get 409 Conflict while the winner's container is still being created, and
    /// they can exhaust their retries before Docker lists it. Behind the gate the first fixture creates the container
    /// and the rest attach to it; the conflict retry is left for a race with another process.
    /// </summary>
    internal static async Task<TContainer> StartSharedAsync<TContainer>(
        string sharedName,
        Func<TContainer> build,
        CancellationToken cancellationToken,
        TimeSpan? imagePullDelay = null
    )
        where TContainer : IContainer
    {
        var gate = _StartGates.GetOrAdd(sharedName, static _ => new SemaphoreSlim(1, 1));

        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            return await _StartWithRetryAsync(disposeOnFailure: false, build, cancellationToken, imagePullDelay)
                .ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    private static async Task<TContainer> _StartWithRetryAsync<TContainer>(
        bool disposeOnFailure,
        Func<TContainer> build,
        CancellationToken cancellationToken,
        TimeSpan? imagePullDelay = null
    )
        where TContainer : IContainer
    {
        for (var attempt = 1; ; attempt++)
        {
            var container = build();

            try
            {
                await ImagePullRetry
                    .StartAsync(container.StartAsync, imagePullDelay ?? ImagePullRetry.DefaultDelay, cancellationToken)
                    .ConfigureAwait(false);
                return container;
            }
            catch (DockerApiException e) when (e.StatusCode == HttpStatusCode.Conflict && attempt < _MaxAttachAttempts)
            {
                // Another process won the create race; its container now carries the name and reuse label, so a
                // later build finds and attaches to it once Docker lists it.
                var delay = Math.Min(250 * attempt, _MaxAttachDelayMilliseconds);
                await Task.Delay(TimeSpan.FromMilliseconds(delay), cancellationToken).ConfigureAwait(false);
            }
            catch when (disposeOnFailure)
            {
                await TryDisposeAsync(container).ConfigureAwait(false);
                throw;
            }
        }
    }

    /// <summary>
    /// Takes this process's lease on the shared container <paramref name="name"/> unless it already holds one: a Docker
    /// volume labelled <see cref="LeaseLabel"/> = <paramref name="name"/> that lives as long as the process.
    /// </summary>
    internal static Task LeaseAsync(string name, CancellationToken cancellationToken)
    {
        return AcquireLeaseAsync(
            name,
            _Leases,
            _LeaseDirectory,
            _LeaseGate,
            _StartResourceReaperAsync,
            static containerName =>
                new VolumeBuilder()
                    .WithName($"{containerName}-lease-{ResourceReaper.DefaultSessionId:N}")
                    .WithLabel(LeaseLabel, containerName)
                    .WithLabel(LeasePidLabel, Environment.ProcessId.ToString(CultureInfo.InvariantCulture))
                    .Build(),
            static (containerName, dir, ct) => RegisterActivityAsync(containerName, dir, ct),
            _EnsureReleaseOnExit,
            cancellationToken
        );
    }

    internal static async Task AcquireLeaseAsync(
        string name,
        ConcurrentDictionary<string, IVolume> leases,
        string? leaseDirectory,
        SemaphoreSlim leaseGate,
        Func<CancellationToken, Task<bool>> startResourceReaper,
        Func<string, IVolume> buildLease,
        Func<string, string, CancellationToken, Task> registerActivity,
        Action registerExitHandler,
        CancellationToken cancellationToken
    )
    {
        if (!string.IsNullOrWhiteSpace(leaseDirectory) && !Path.IsPathFullyQualified(leaseDirectory))
        {
            throw new InvalidOperationException("HEADLESS_TESTCONTAINERS_LEASE_DIR requires an absolute path.");
        }

        await leaseGate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            if (leases.ContainsKey(name))
            {
                return;
            }

            _ = await startResourceReaper(cancellationToken).ConfigureAwait(false);

            // The volume carries the resource reaper's session label (the builder's default) and this process's PID,
            // so Ryuk removes it after exit and a host cleanup can detect and prune an orphaned lease if Ryuk dies.
            var lease = buildLease(name);
            await lease.CreateAsync(cancellationToken).ConfigureAwait(false);

            if (!string.IsNullOrWhiteSpace(leaseDirectory))
            {
                try
                {
                    await registerActivity(name, leaseDirectory, cancellationToken).ConfigureAwait(false);
                }
                catch
                {
                    await _TryDeleteLeaseAsync(lease).ConfigureAwait(false);
                    throw;
                }
            }

            leases[name] = lease;
            registerExitHandler();
        }
        finally
        {
            leaseGate.Release();
        }
    }

    private static void _EnsureReleaseOnExit()
    {
        if (!_releaseOnExit)
        {
            // Release the leases on normal process exit even when Ryuk is running, so a slow or interrupted reaper
            // never leaves an orphaned lease behind to pin an idle shared container.
            _releaseOnExit = true;
            AppDomain.CurrentDomain.ProcessExit += static (_, _) => _ReleaseLeases();
        }
    }

    private static async Task _TryDeleteLeaseAsync(IVolume lease)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await lease.DeleteAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            // Best-effort cleanup of an uncommitted lease volume; never mask the primary failure.
            await Console
                .Error.WriteLineAsync(
                    $"Could not clean up uncommitted lease {lease.Name}: {e.GetBaseException().Message}"
                )
                .ConfigureAwait(false);
        }
    }

    // The host holds the same exclusive lock through its lease check and removal. If it got there first,
    // wait until the old server is gone before doing any lookup. The directory mtime records even a short
    // run between sweeps. A crash leaves a marker for the host to retire after checking the Docker leases.
    internal static async Task RegisterActivityAsync(
        string name,
        string leaseDirectory,
        CancellationToken cancellationToken,
        TimeSpan? retryDelay = null,
        int maxAttempts = 400,
        Action<int>? beforeOpenGate = null
    )
    {
        var delay = retryDelay ?? TimeSpan.FromMilliseconds(100);
        var directoryPath = Path.Combine(leaseDirectory, name);
        var gate = Path.Combine(directoryPath, "gate");

        for (var attempt = 0; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                Directory.CreateDirectory(directoryPath);
                beforeOpenGate?.Invoke(attempt);
                using var handle = File.OpenHandle(gate, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                Directory.CreateDirectory(Path.Combine(directoryPath, ResourceReaper.DefaultSessionId.ToString("N")));
                return;
            }
            catch (IOException) when (attempt < maxAttempts)
            {
                if (delay > TimeSpan.Zero)
                {
#pragma warning disable MA0166 // Retry backoff waits real time; tests pass TimeSpan.Zero.
                    await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
#pragma warning restore MA0166
                }
            }
        }
    }

    // Returns whether Ryuk runs for this process, starting it when enabled and not yet started: a shared container
    // never starts it (reuse opts out of the reaper), so a process that only attaches to shared containers would
    // otherwise have none to remove its leases.
    private static async Task<bool> _StartResourceReaperAsync(CancellationToken cancellationToken)
    {
        if (!TestcontainersSettings.ResourceReaperEnabled)
        {
            return false;
        }

        if (!ResourceReaper.IsUnavailable)
        {
            return true;
        }

        var endpoint = TestcontainersSettings.OS.DockerEndpointAuthConfig;

        if (endpoint is null)
        {
            return false;
        }

        await HeadlessResourceReaperFixture
            .StartAsync(
                async token =>
                    _ = await ResourceReaper
                        .GetAndStartDefaultAsync(endpoint, ConsoleLogger.Instance, isWindowsEngineEnabled: false, token)
                        .ConfigureAwait(false),
                static _ => { },
                cancellationToken
            )
            .ConfigureAwait(false);

        return true;
    }

    private static void _ReleaseLeases()
    {
        ReleaseLeases(_Leases, _LeaseDirectory, TimeSpan.FromSeconds(5), ResourceReaper.DefaultSessionId.ToString("N"));
    }

    internal static void ReleaseLeases(
        ConcurrentDictionary<string, IVolume> leases,
        string? leaseDirectory,
        TimeSpan timeout,
        string sessionId,
        TextWriter? errorWriter = null
    )
    {
        var snapshot = leases.ToArray();

        if (snapshot.Length == 0)
        {
            return;
        }

        var writer = errorWriter ?? Console.Error;
#pragma warning disable CA2000 // Disposed by the Task.WhenAll continuation once every delete finishes, so timed-out deletes never see a disposed token source.
        var cts = new CancellationTokenSource(timeout);
#pragma warning restore CA2000
        var tasks = new Task[snapshot.Length];

        for (var i = 0; i < snapshot.Length; i++)
        {
            var (name, lease) = snapshot[i];
            tasks[i] = _ReleaseSingleLeaseAsync(name, lease, leaseDirectory, sessionId, writer, cts.Token);
        }

        var all = Task.WhenAll(tasks);
        _ = all.ContinueWith(
            static (_, state) => ((CancellationTokenSource)state!).Dispose(),
            cts,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default
        );

#pragma warning disable VSTHRD002, CA1849 // ProcessExit handlers are synchronous; one bounded wait releases all leases concurrently before exit.
        _ = all.Wait(timeout);
#pragma warning restore VSTHRD002, CA1849
    }

    private static async Task _ReleaseSingleLeaseAsync(
        string name,
        IVolume lease,
        string? leaseDirectory,
        string sessionId,
        TextWriter errorWriter,
        CancellationToken cancellationToken
    )
    {
        try
        {
            await lease.DeleteAsync(cancellationToken).ConfigureAwait(false);

            if (!string.IsNullOrWhiteSpace(leaseDirectory))
            {
                Directory.Delete(Path.Combine(leaseDirectory, name, sessionId));
            }
        }
        catch (DirectoryNotFoundException)
        {
            // The host can retire the marker as soon as the Docker lease disappears.
        }
        catch (Exception e)
        {
            // Best effort on the way out: a lease left behind only keeps its container alive.
            await errorWriter
                .WriteLineAsync(
                    $"Could not release the shared container lease {lease.Name}: {e.GetBaseException().Message}".AsMemory(),
                    CancellationToken.None
                )
                .ConfigureAwait(false);
        }
    }
}
