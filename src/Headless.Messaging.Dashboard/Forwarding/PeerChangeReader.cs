// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using Headless.Dashboard;
using Microsoft.Extensions.Logging;

namespace Headless.Messaging.Dashboard;

/// <summary>
/// Relays another node's changes to this node's streams while a stream watches one of that node's topics, such as
/// <c>messaging.received@node-b</c>: it reads the node's change feed about once a second and republishes each change
/// with the node in its target.
/// </summary>
/// <remarks>
/// <para>
/// One reader runs per watched node, and it stops when the last stream watching the node closes. A topic names its node
/// as the browser chose it, so a node discovery has not listed only waits: it reads discovery about once a second,
/// sends the node nothing, and its views are never marked stale. Its reader starts on the first discovery read that
/// lists it.
/// </para>
/// <para>
/// A node that does not answer, or leaves discovery after it was listed, is reported stale on the first failed read,
/// and only that node's views show it. A node that left discovery loses its cursor, so it starts over when it comes
/// back.
/// </para>
/// <para>
/// A cursor the node no longer knows, such as after it restarted, is answered with <c>410</c>; the reader then starts
/// a new cursor and tells the node's views to refetch, because the changes in between were missed.
/// </para>
/// </remarks>
internal sealed class PeerChangeReader(
    MessagingForwarding forwarding,
    IDashboardEventPublisher publisher,
    TimeProvider timeProvider,
    ILogger<PeerChangeReader> logger
) : IDisposable
{
    /// <summary>How often a watched node's change feed is read.</summary>
    internal static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(1);

    // A failing node is read less often, but never less than every few seconds, so a node that comes back is shown
    // fresh again soon.
    private const int _MaxSkippedTicks = 3;

    private readonly Dictionary<string, PeerWatch> _watches = [with(StringComparer.Ordinal)];
    private readonly Lock _lock = new();

    /// <summary>
    /// Counts one more watcher of <paramref name="node"/>, and starts relaying it once discovery lists it.
    /// </summary>
    public void Watch(string node)
    {
        if (!forwarding.IsEnabled || forwarding.Directory.IsLocal(node))
        {
            return;
        }

        PeerWatch watch;

        lock (_lock)
        {
            if (_watches.TryGetValue(node, out var existing))
            {
                existing.Count++;

                return;
            }

            watch = new PeerWatch();
            _watches[node] = watch;
        }

        // The shell's callback must return at once, so the discovery lookup runs off its thread.
        _ = Task.Run(() => _StartWhenDiscoveredAsync(node, watch));
    }

    /// <summary>Counts one fewer watcher of <paramref name="node"/>, and stops relaying it after the last.</summary>
    public void Unwatch(string node)
    {
        lock (_lock)
        {
            if (!_watches.TryGetValue(node, out var watch) || --watch.Count > 0)
            {
                return;
            }

            _watches.Remove(node);
            watch.Stop.Cancel();
            watch.Stop.Dispose();
        }
    }

    /// <summary>Returns whether any stream watches <paramref name="node"/>, relayed or waiting for discovery.</summary>
    internal bool IsWatching(string node)
    {
        lock (_lock)
        {
            return _watches.ContainsKey(node);
        }
    }

    /// <summary>Returns whether <paramref name="node"/> is relayed now.</summary>
    internal bool IsRelaying(string node)
    {
        lock (_lock)
        {
            return _watches.TryGetValue(node, out var watch) && watch.Loop is not null;
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            foreach (var watch in _watches.Values)
            {
                watch.Stop.Cancel();
                watch.Stop.Dispose();
            }

            _watches.Clear();
        }
    }

    // Reads discovery once per interval until it lists the node: a read sends no call to the node and publishes
    // nothing, so a topic naming a node discovery never lists costs only the cached discovery lookups.
    private async Task _StartWhenDiscoveredAsync(string node, PeerWatch watch)
    {
        try
        {
            var cancellationToken = watch.Stop.Token;
            using var timer = new PeriodicTimer(PollInterval, timeProvider);

            do
            {
                if (await forwarding.Directory.FindAsync(node, cancellationToken).ConfigureAwait(false) is not null)
                {
                    _Start(node, watch);

                    return;
                }
            } while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException)
        {
            // Unwatched before discovery listed the node.
        }
        catch (ObjectDisposedException)
        {
            // Unwatched before the wait started.
        }
    }

    private void _Start(string node, PeerWatch watch)
    {
        lock (_lock)
        {
            // The watch may have ended, or been replaced by a new one, while discovery was read.
            if (_watches.TryGetValue(node, out var current) && ReferenceEquals(current, watch) && watch.Loop is null)
            {
                var token = watch.Stop.Token;
                watch.Loop = Task.Run(() => _RunAsync(node, token));
            }
        }
    }

    private async Task _RunAsync(string node, CancellationToken cancellationToken)
    {
        string? cursor = null;
        var lostFeed = false;
        var stale = false;
        var failures = 0;
        var skip = 0;

        try
        {
            using var timer = new PeriodicTimer(PollInterval, timeProvider);

            do
            {
                if (skip > 0)
                {
                    skip--;
                    continue;
                }

                (string? Cursor, bool Ok, bool Reset) read;

                try
                {
                    read = await _ReadOnceAsync(node, cursor, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
                {
                    // Any unexpected failure counts as a failed read; the node is shown stale and back-off applies.
                    logger.PeerChangesFailed(exception, node);
                    read = (cursor, false, false);
                }

                var (next, ok, reset) = read;

                // A node that fails before a cursor is established, or loses its cursor while away from discovery,
                // starts at its latest change when it recovers; views reset then so they do not keep stale or failed
                // loads from while it was gone.
                if (next is null && (!ok || (cursor is not null && !reset)))
                {
                    lostFeed = true;
                }
                else if (cursor is null && next is not null && lostFeed)
                {
                    reset = true;
                    lostFeed = false;
                }

                cursor = next;

                if (reset)
                {
                    publisher.PublishNodeReset(MessagingDashboardOptions.ModuleId, node);
                }

                if (ok == stale)
                {
                    stale = !ok;
                    publisher.PublishNodeStale(MessagingDashboardOptions.ModuleId, node, stale);
                }

                failures = ok ? 0 : failures + 1;
                skip = ok ? 0 : Math.Min((1 << Math.Min(failures, 4)) - 1, _MaxSkippedTicks);
            } while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Unwatched: the loop ends with its last watcher.
        }
        catch (ObjectDisposedException) when (cancellationToken.IsCancellationRequested)
        {
            // Unwatched while a read was starting.
        }
    }

    private async Task<(string? Cursor, bool Ok, bool Reset)> _ReadOnceAsync(
        string node,
        string? cursor,
        CancellationToken cancellationToken
    )
    {
        var peer = await forwarding.Directory.FindAsync(node, cancellationToken).ConfigureAwait(false);

        if (peer is null)
        {
            return (null, false, false);
        }

        if (cursor is null)
        {
            var start = await forwarding
                .Client.SendAsync(
                    peer,
                    MessagingDashboardOptions.ModuleId,
                    forwarding.NodeName,
                    HttpMethod.Get,
                    "/peer/changes/start",
                    user: null,
                    operate: false,
                    payload: false,
                    json: null,
                    cancellationToken
                )
                .ConfigureAwait(false);

            if (!start.IsSuccess)
            {
                return (null, false, false);
            }

            var started = PeerResponseReader.ReadJson<PeerCursor>(start.Body);

            return !string.IsNullOrEmpty(started?.Cursor) ? (started.Cursor, true, false) : (null, false, false);
        }

        // One page per interval falls further behind on every interval once the node's writes outpace a page, so a
        // full page is followed by the next one at once, up to the cap the local reader uses. Each published page
        // moves the cursor, so a read that fails later in the interval keeps the pages already relayed.
        for (var read = 1; ; read++)
        {
            var response = await forwarding
                .Client.SendAsync(
                    peer,
                    MessagingDashboardOptions.ModuleId,
                    forwarding.NodeName,
                    HttpMethod.Get,
                    "/peer/changes?cursor=" + Uri.EscapeDataString(cursor),
                    user: null,
                    operate: false,
                    payload: false,
                    json: null,
                    cancellationToken
                )
                .ConfigureAwait(false);

            if (response.Answered && response.Status == (int)HttpStatusCode.Gone)
            {
                logger.PeerCursorUnknown(node);

                return (null, true, true);
            }

            if (!response.IsSuccess)
            {
                return (cursor, false, false);
            }

            var batch = PeerResponseReader.ReadJson<DashboardChangeBatch>(response.Body);

            if (
                batch is null
                || string.IsNullOrEmpty(batch.Cursor)
                || batch.UnavailableSources.Any(static source => source is null)
                || batch.Changes.Any(static change =>
                    change is null
                    || change.Target is null
                    || string.IsNullOrEmpty(change.Target.Module)
                    || string.IsNullOrEmpty(change.Target.Kind)
                    || string.IsNullOrEmpty(change.Target.Id)
                    || string.IsNullOrEmpty(change.Version)
                )
            )
            {
                return (cursor, false, false);
            }

            if (batch.Changes.Count > 0)
            {
                forwarding.ForgetResolved(node);
            }

            foreach (var change in batch.Changes)
            {
                // The node's own changes name no node; the topic a stream watches here does.
                publisher.Publish(change with { Target = change.Target with { Node = node } });
            }

            cursor = batch.Cursor;

            if (!batch.HasMore || read >= ChangeReader.MaxReadsPerTick)
            {
                return (cursor, true, false);
            }
        }
    }

    private sealed class PeerWatch
    {
        public int Count { get; set; } = 1;

        public CancellationTokenSource Stop { get; } = new();

        public Task? Loop { get; set; }
    }
}

/// <summary>A peer's change cursor.</summary>
internal sealed record PeerCursor(string Cursor);

internal static partial class PeerChangeReaderLog
{
    [LoggerMessage(
        EventId = 2153,
        EventName = "MessagingDashboardPeerCursorUnknown",
        Level = LogLevel.Information,
        Message = "Messaging node {Node} no longer knows the change cursor; its views are told to refetch"
    )]
    public static partial void PeerCursorUnknown(this ILogger logger, string node);

    [LoggerMessage(
        EventId = 2154,
        EventName = "MessagingDashboardPeerChangesFailed",
        Level = LogLevel.Warning,
        Message = "The Messaging dashboard could not read changes from node {Node}; its views are shown as stale"
    )]
    public static partial void PeerChangesFailed(this ILogger logger, Exception exception, string node);
}
