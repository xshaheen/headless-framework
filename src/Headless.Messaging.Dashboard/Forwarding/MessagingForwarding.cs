// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using Headless.Dashboard;
using Microsoft.Extensions.Options;

namespace Headless.Messaging.Dashboard;

/// <summary>
/// Sends the module's work for another node's objects to that node: commands and Operations on its rows, Needs you,
/// id lookup, payloads, and, on a dashboard-only host, the sidebar counts and Overview of the node it opens on.
/// </summary>
/// <remarks>
/// A call that is itself forwarded is always served here: a peer never forwards again, so two nodes cannot loop.
/// A peer that does not answer is reported by its state; this node's own data never stands in for it.
/// </remarks>
internal sealed class MessagingForwarding(
    PeerDirectory directory,
    ForwardingClient client,
    MessagingDashboardOptions options,
    IOptions<HeadlessDashboardOptions> dashboard,
    TimeProvider timeProvider,
    IDashboardEventPublisher publisher,
    bool standalone
)
{
    /// <summary>How long one peer's Needs you answer is shown before the peer is asked again.</summary>
    internal static readonly TimeSpan AttentionLifetime = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How long one peer's answer to an id lookup is reused, so the lookups a single search makes, and repeated ones,
    /// ask each peer once.
    /// </summary>
    internal static readonly TimeSpan ResolveLifetime = TimeSpan.FromSeconds(5);

    internal static readonly JsonSerializerOptions JsonOptions = CommandEndpoints.JsonOptions;

    // Lookup text is the caller's, so the reused answers are bounded to at most this many entries.
    private const int _MaxResolveEntries = 1_024;

    private readonly ConcurrentDictionary<string, (DashboardAttentionAnswer Answer, DateTimeOffset At)> _attention =
        new(StringComparer.Ordinal);

    private readonly ConcurrentDictionary<ResolveKey, ResolveEntry> _resolved = new();
    private long _resolveSequence;

    public PeerDirectory Directory => directory;

    public ForwardingClient Client => client;

    public string NodeName => options.EffectiveNodeName;

    /// <summary>Gets a value indicating whether this host reads no store and serves every node through forwarding.</summary>
    public bool IsStandalone => standalone;

    public bool IsEnabled => directory.IsEnabled;

    /// <summary>Returns whether the request reached this node from another node.</summary>
    public static bool IsForwarded(ClaimsPrincipal? user) => DashboardForwarding.IsForwarded(user);

    /// <summary>Returns whether a forwarded call may only read here.</summary>
    public static bool IsViewOnly(ClaimsPrincipal? user) => DashboardForwarding.IsViewOnly(user);

    private Task<ForwardResponse> _SendAsync(
        DiscoveredPeer peer,
        HttpMethod method,
        string path,
        ClaimsPrincipal? user,
        bool operate,
        bool payload,
        byte[]? json,
        CancellationToken cancellationToken
    ) =>
        client.SendAsync(
            peer,
            MessagingDashboardOptions.ModuleId,
            options.EffectiveNodeName,
            method,
            path,
            user,
            operate,
            payload,
            json,
            cancellationToken
        );

    /// <summary>Returns the node an object id names, or null when the id names none.</summary>
    public static string? NodeOf(string kind, string id)
    {
        return kind switch
        {
            MessagingViews.PublishedKind or MessagingViews.ReceivedKind => MessagingObjectId.TryParse(
                id,
                out var objectId
            )
                ? objectId.Node
                : null,
            MessagingViews.CircuitKind => MessagingViews.TryParseCircuitId(id, out var node, out _) ? node : null,
            MessagingViews.NodeKind => id,
            _ => null,
        };
    }

    /// <summary>Returns the peer a request should go to, or null when this node serves it.</summary>
    public async Task<DiscoveredPeer?> PeerForAsync(
        string? node,
        ClaimsPrincipal? user,
        CancellationToken cancellationToken
    )
    {
        if (!IsEnabled || IsForwarded(user) || node is null)
        {
            return null;
        }

        return await directory.FindAsync(node, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The node a dashboard-only host opens on: the first one discovery lists.</summary>
    public async Task<DiscoveredPeer?> DefaultPeerAsync(CancellationToken cancellationToken)
    {
        var peers = await directory.GetPeersAsync(cancellationToken).ConfigureAwait(false);

        return peers.Count > 0 ? peers[0] : null;
    }

    public async Task<DashboardCommandResult> ExecuteAsync(
        DashboardCommandRequest request,
        Func<DashboardCommandRequest, CancellationToken, Task<DashboardCommandResult>> local,
        CancellationToken cancellationToken
    )
    {
        var kind = MessagingCommands
            .All.FirstOrDefault(c => string.Equals(c.Id, request.CommandId, StringComparison.Ordinal))
            ?.ObjectKind;

        if (kind is null || !IsEnabled || IsForwarded(request.User))
        {
            return await local(request, cancellationToken).ConfigureAwait(false);
        }

        var groups = new Dictionary<string, (DiscoveredPeer? Peer, List<string> Ids)>(StringComparer.Ordinal);

        foreach (var id in request.Ids)
        {
            var peer = await directory.FindAsync(NodeOf(kind, id), cancellationToken).ConfigureAwait(false);
            var key = peer?.Name ?? string.Empty;

            if (!groups.TryGetValue(key, out var group))
            {
                groups[key] = group = (peer, []);
            }

            group.Ids.Add(id);
        }

        if (groups.Count == 1 && groups.ContainsKey(string.Empty))
        {
            return await local(request, cancellationToken).ConfigureAwait(false);
        }

        var rows = new Dictionary<string, DashboardRowResult>(StringComparer.Ordinal);

        foreach (var (_, (peer, ids)) in groups)
        {
            if (peer is null)
            {
                var answer = await local(request with { Ids = ids }, cancellationToken).ConfigureAwait(false);

                if (answer.Refusal is not null && request.Ids.Count == 1)
                {
                    return answer;
                }

                foreach (var row in answer.Rows)
                {
                    rows[row.Id] = row;
                }

                continue;
            }

            var result = await _RunOnPeerAsync(peer, request, ids, cancellationToken).ConfigureAwait(false);

            if (result.Refusal is not null && request.Ids.Count == 1)
            {
                return result;
            }

            foreach (var row in result.Rows)
            {
                rows[row.Id] = row;
            }
        }

        return new DashboardCommandResult
        {
            Rows =
            [
                .. request.Ids.Select(id =>
                    rows.TryGetValue(id, out var row)
                        ? row
                        : new DashboardRowResult { Id = id, Outcome = DashboardRowOutcome.Failed }
                ),
            ],
        };
    }

    public async Task<IReadOnlyList<DashboardCommandAvailability>> GetAllowedAsync(
        DashboardAllowedCommandsRequest request,
        Func<
            DashboardAllowedCommandsRequest,
            CancellationToken,
            Task<IReadOnlyList<DashboardCommandAvailability>>
        > local,
        CancellationToken cancellationToken
    )
    {
        if (!IsEnabled || IsForwarded(request.User))
        {
            return await local(request, cancellationToken).ConfigureAwait(false);
        }

        var localTargets = new List<ObjectRef>();
        var remote = new Dictionary<string, (DiscoveredPeer Peer, List<ObjectRef> Targets)>(StringComparer.Ordinal);

        foreach (var target in request.Targets)
        {
            var peer = await directory
                .FindAsync(NodeOf(target.Kind, target.Id), cancellationToken)
                .ConfigureAwait(false);

            if (peer is null)
            {
                localTargets.Add(target);
            }
            else if (remote.TryGetValue(peer.Name, out var group))
            {
                group.Targets.Add(target);
            }
            else
            {
                remote[peer.Name] = (peer, [target]);
            }
        }

        var answers = new List<DashboardCommandAvailability>();

        if (localTargets.Count > 0)
        {
            answers.AddRange(
                await local(request with { Targets = localTargets }, cancellationToken).ConfigureAwait(false)
            );
        }

        foreach (var (_, (peer, targets)) in remote)
        {
            answers.AddRange(
                await _AllowedOnPeerAsync(peer, targets, request.User, cancellationToken).ConfigureAwait(false)
            );
        }

        return answers;
    }

    /// <summary>Returns the peer an Operation's filter names, or null when this node runs it.</summary>
    public async Task<DiscoveredPeer?> PeerOfFilterAsync(
        JsonElement filter,
        ClaimsPrincipal user,
        CancellationToken cancellationToken
    )
    {
        var node =
            filter.ValueKind == JsonValueKind.Object
            && filter.TryGetProperty("node", out var value)
            && value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;
        var peer = await PeerForAsync(node, user, cancellationToken).ConfigureAwait(false);

        if (peer is null && standalone && node is null && !IsForwarded(user))
        {
            peer = await DefaultPeerAsync(cancellationToken).ConfigureAwait(false);
        }

        return peer;
    }

    public async Task<DashboardOperationScope> PrepareOnPeerAsync(
        DiscoveredPeer peer,
        DashboardOperationScopeRequest request,
        CancellationToken cancellationToken
    )
    {
        // The peer applies its own row limit and sample size, so only the filter crosses.
        var body = JsonSerializer.SerializeToUtf8Bytes(new PeerScopeBody(request.Filter), JsonOptions);
        var response = await _SendAsync(
                peer,
                HttpMethod.Post,
                "/peer/operations/" + Uri.EscapeDataString(request.CommandId) + "/scope",
                request.User,
                operate: true,
                payload: request.CanReadPayload,
                body,
                cancellationToken
            )
            .ConfigureAwait(false);

        // A scope past the peer's limit is answered as the module contract asks, one past the limit, so the shell
        // refuses it with the error a local confirm answers. The peer signed no mark for it, so no chunk can run.
        if (
            response.Answered
            && response.Status == (int)HttpStatusCode.BadRequest
            && string.Equals(_Rule(response, "filter"), "maxCount", StringComparison.Ordinal)
        )
        {
            return new DashboardOperationScope
            {
                Count = (long)request.CountLimit + 1,
                Sample = [],
                HighWaterMark = string.Empty,
            };
        }

        return _Read<DashboardOperationScope>(peer, response, static scope =>
            scope.Sample.All(static item => item is not null)
        );
    }

    public async Task<DashboardOperationChunk> RunChunkOnPeerAsync(
        DiscoveredPeer peer,
        DashboardOperationChunkRequest request,
        CancellationToken cancellationToken
    )
    {
        // The mark is the scope the peer signed at the scope step; the peer reads the filter from it and applies its
        // own chunk size, so neither crosses.
        var body = JsonSerializer.SerializeToUtf8Bytes(
            new PeerChunkBody(request.HighWaterMark, request.Cursor, request.Arguments, request.Reason),
            JsonOptions
        );
        var response = await _SendAsync(
                peer,
                HttpMethod.Post,
                "/peer/operations/" + Uri.EscapeDataString(request.CommandId) + "/chunk",
                request.User,
                operate: true,
                payload: request.CanReadPayload,
                body,
                cancellationToken
            )
            .ConfigureAwait(false);

        // Whatever the answer, the chunk may have changed rows the peer's reused lookups show.
        ForgetResolved(peer.Name);

        var chunk = _Read<DashboardOperationChunk>(peer, response, static chunk =>
            chunk.Rows.All(static row => row is { Id.Length: > 0 })
        );
        _PublishRemoved(peer, request.CommandId, chunk.Rows);

        return chunk;
    }

    /// <summary>
    /// Adds every peer's Needs you to this node's, each item labelled with its node, and an item for each peer whose
    /// last forwarded call failed.
    /// </summary>
    public async Task<DashboardAttentionAnswer> GetAttentionAsync(
        DashboardAttentionAnswer local,
        CancellationToken cancellationToken
    )
    {
        if (!IsEnabled)
        {
            return local;
        }

        var peers = await directory.GetPeersAsync(cancellationToken).ConfigureAwait(false);

        if (peers.Count == 0)
        {
            _attention.Clear();

            return standalone
                ? new DashboardAttentionAnswer
                {
                    Items = [],
                    UnavailableSources = ["No Messaging node reachable. " + directory.DiscoveryState],
                }
                : local;
        }

        _ForgetDepartedAttention(peers);

        var items = new List<DashboardAttentionItem>(
            local.Items.Select(item => _Label(item, options.EffectiveNodeName, peer: false))
        );
        var unavailable = new List<string>(local.UnavailableSources);
        var answers = await Task.WhenAll(peers.Select(peer => _PeerAttentionAsync(peer, cancellationToken)))
            .ConfigureAwait(false);
        var anyAnswered = false;

        for (var i = 0; i < peers.Count; i++)
        {
            var peer = peers[i];
            var (answer, unreadable) = answers[i];

            if (answer is not null)
            {
                anyAnswered = true;
                items.AddRange(answer.Items.Select(item => _Label(item, peer.Name, peer: true)));
                unavailable.AddRange(answer.UnavailableSources.Select(source => $"{source} on node {peer.Name}"));
            }
            else if (unreadable is not null)
            {
                unavailable.Add(unreadable);
            }

            if (directory.StatusOf(peer.Name) is { State: not (PeerState.Answering or PeerState.ViewOnly) } status)
            {
                items.Add(
                    new DashboardAttentionItem
                    {
                        Id = "node-state:" + peer.Name,
                        GroupKey = "node-state:" + peer.Name,
                        Title = status.State.Describe(peer.Name),
                        Severity = DashboardAttentionSeverity.Critical,
                        Count = 1,
                        LastSeenAt = status.At,
                        Target = MessagingViews.Ref(MessagingViews.NodeKind, peer.Name),
                    }
                );
            }
        }

        if (standalone && !anyAnswered)
        {
            unavailable.Add("No Messaging node reachable. " + directory.DiscoveryState);
        }

        return new DashboardAttentionAnswer { Items = items, UnavailableSources = unavailable };
    }

    /// <summary>
    /// Adds the peers' matches for an id lookup to this node's: only the named node's for a full object id, which no
    /// other node holds, and every peer's otherwise.
    /// </summary>
    /// <remarks>
    /// Each peer's answer is reused for <see cref="ResolveLifetime"/>, and concurrent lookups of the same text share
    /// one call. A command or an Operation chunk this node sends to a peer, and a change relayed from it, drops that
    /// peer's reused answers. A failed call is not reused.
    /// </remarks>
    public async Task<IReadOnlyList<DashboardObject>> ResolveAsync(
        IReadOnlyList<DashboardObject> local,
        string query,
        ClaimsPrincipal? user,
        CancellationToken cancellationToken
    )
    {
        if (!IsEnabled || IsForwarded(user))
        {
            return local;
        }

        IReadOnlyList<DiscoveredPeer> peers = MessagingObjectId.TryParse(query, out var objectId)
            ? await directory.FindAsync(objectId.Node, cancellationToken).ConfigureAwait(false) is { } owner
                ? [owner]
                : []
            : await directory.GetPeersAsync(cancellationToken).ConfigureAwait(false);

        var answers = await Task.WhenAll(peers.Select(peer => _ResolveOnPeerAsync(peer, query, cancellationToken)))
            .ConfigureAwait(false);

        return [.. local, .. answers.SelectMany(static answer => answer)];
    }

    /// <summary>
    /// Asks every peer for the rows of <paramref name="correlationId"/>, each peer's call bounded by
    /// <see cref="PeerTraceTimeout"/>, and returns each peer's part in discovery order. A peer that does not answer in
    /// time, or at all, is named in its part's unavailable sources.
    /// </summary>
    /// <remarks>
    /// The id travels in the body of a <c>POST</c>, never in the URL, at view access and without the operator, and a
    /// call that is itself forwarded asks no peer.
    /// </remarks>
    public async Task<IReadOnlyList<MessagingTracePart>> GetTraceAsync(
        string correlationId,
        int limit,
        ClaimsPrincipal? user,
        CancellationToken cancellationToken
    )
    {
        if (!IsEnabled || IsForwarded(user))
        {
            return [];
        }

        var peers = await directory.GetPeersAsync(cancellationToken).ConfigureAwait(false);

        if (peers.Count == 0)
        {
            return [];
        }

        var body = JsonSerializer.SerializeToUtf8Bytes(new PeerTraceBody(correlationId, limit), JsonOptions);

        return await Task.WhenAll(peers.Select(peer => _TraceOnPeerAsync(peer, body, cancellationToken)))
            .ConfigureAwait(false);
    }

    /// <summary>Drops the id lookup answers reused for <paramref name="node"/>, because its rows changed.</summary>
    public void ForgetResolved(string node)
    {
        foreach (var key in _resolved.Keys)
        {
            if (string.Equals(key.Node, node, StringComparison.Ordinal))
            {
                _resolved.TryRemove(key, out _);
            }
        }
    }

    internal Task WaitPendingResolvesAsync() =>
        Task.WhenAll(
            _resolved.Values.Select(static entry =>
                entry.Answer.IsValueCreated ? entry.Answer.Value : Task.CompletedTask
            )
        );

    public async Task<DashboardPayload?> GetPayloadAsync(
        DiscoveredPeer peer,
        ObjectRef target,
        CancellationToken cancellationToken
    )
    {
        var response = await _SendAsync(
                peer,
                HttpMethod.Get,
                "/peer/payload?kind=" + Uri.EscapeDataString(target.Kind) + "&id=" + Uri.EscapeDataString(target.Id),
                user: null,
                operate: false,
                // The shell reaches this only after it found the user may read payloads.
                payload: true,
                json: null,
                cancellationToken
            )
            .ConfigureAwait(false);

        if (response.Answered && response.Status == (int)HttpStatusCode.NotFound)
        {
            return null;
        }

        return _Read<DashboardPayload>(
            peer,
            response,
            static payload => payload.Headers.Values.All(static value => value is not null),
            isCommand: false
        );
    }

    /// <summary>
    /// Asks <paramref name="peer"/> whether it holds the sequential intake lock <paramref name="resource"/>, and for
    /// <paramref name="consumer"/>'s waiting count there; <see langword="null"/> when the peer did not answer.
    /// </summary>
    public async Task<PeerIntakeHold?> GetIntakeHoldAsync(
        DiscoveredPeer peer,
        string resource,
        string consumer,
        CancellationToken cancellationToken
    )
    {
        var response = await _SendAsync(
                peer,
                HttpMethod.Get,
                "/peer/sequential?resource="
                    + Uri.EscapeDataString(resource)
                    + "&consumer="
                    + Uri.EscapeDataString(consumer),
                user: null,
                operate: false,
                payload: false,
                json: null,
                cancellationToken
            )
            .ConfigureAwait(false);

        return response.IsSuccess ? PeerResponseReader.ReadJson<PeerIntakeHold>(response.Body) : null;
    }

    /// <summary>Reads a dashboard-only host's sidebar counts or Overview from the node it opens on.</summary>
    public async Task<T?> ReadFromDefaultAsync<T>(
        string path,
        CancellationToken cancellationToken,
        Func<T, bool>? isValid = null
    )
        where T : class
    {
        if (await DefaultPeerAsync(cancellationToken).ConfigureAwait(false) is not { } peer)
        {
            return null;
        }

        var response = await _SendAsync(
                peer,
                HttpMethod.Get,
                path,
                user: null,
                operate: false,
                payload: false,
                json: null,
                cancellationToken
            )
            .ConfigureAwait(false);

        if (!response.IsSuccess || PeerResponseReader.ReadJson<T>(response.Body) is not { } value)
        {
            return null;
        }

        return isValid is null || isValid(value) ? value : null;
    }

    private async Task<IReadOnlyList<DashboardObject>> _ResolveOnPeerAsync(
        DiscoveredPeer peer,
        string query,
        CancellationToken cancellationToken
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        var key = new ResolveKey(peer.Name, query);
        var now = timeProvider.GetUtcNow();
        var entry = _resolved.AddOrUpdate(
            key,
            static (k, state) => state.Self._NewResolveEntry(k, state.Peer, state.Query, state.Now),
            static (k, existing, state) =>
                state.Now - existing.At < ResolveLifetime
                    ? existing
                    : state.Self._NewResolveEntry(k, state.Peer, state.Query, state.Now),
            (Self: this, Peer: peer, Query: query, Now: now)
        );

        if (_resolved.Count > _MaxResolveEntries)
        {
            _TrimResolved(key, now);
        }

        // The call is shared by every lookup waiting on it, so one caller leaving does not cancel it; the read
        // timeout bounds it. The shared task itself removes a failed or empty slot before it completes.
        var task = entry.Answer.Value;

        try
        {
            return await task.WaitAsync(cancellationToken).ConfigureAwait(false) ?? [];
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            ModuleFanOut.ObserveLateFailure(task);
            throw;
        }
    }

    /// <summary>
    /// How long a trace waits for one peer: halfway from <paramref name="storeTimeout"/> to
    /// <paramref name="aggregationTimeout"/>, 1.75 seconds with the defaults.
    /// </summary>
    /// <remarks>
    /// The peer spends up to <paramref name="storeTimeout"/> reading its own stores before it answers, so a wait of
    /// only that long names a peer with one slow store "not answering" though its answer was on the way. The other half
    /// of the gap is left to the network and to this node, which must still merge the parts and answer before the
    /// shell's <paramref name="aggregationTimeout"/> marks the whole module stale. The startup check keeps
    /// <paramref name="storeTimeout"/> below <paramref name="aggregationTimeout"/>, so the wait falls strictly between
    /// them.
    /// </remarks>
    internal static TimeSpan PeerTraceTimeout(TimeSpan storeTimeout, TimeSpan aggregationTimeout) =>
        storeTimeout + ((aggregationTimeout - storeTimeout) / 2);

    private async Task<MessagingTracePart> _TraceOnPeerAsync(
        DiscoveredPeer peer,
        byte[] body,
        CancellationToken cancellationToken
    )
    {
        // A POST waits as long as a write by default; a trace read waits only until the shell's window is nearly spent.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(PeerTraceTimeout(options.StoreTimeout, dashboard.Value.AggregationTimeout));
        ForwardResponse response;

        try
        {
            response = await _SendAsync(
                    peer,
                    HttpMethod.Post,
                    "/peer/trace",
                    user: null,
                    operate: false,
                    payload: false,
                    body,
                    deadline.Token
                )
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return MessagingTracePart.Unavailable(PeerState.NotAnswering.Describe(peer.Name));
        }

        if (!response.IsSuccess)
        {
            return MessagingTracePart.Unavailable(
                response.Answered
                    ? $"Node {peer.Name} answered {response.Status.ToString(CultureInfo.InvariantCulture)}"
                    : response.State.Describe(peer.Name)
            );
        }

        if (
            PeerResponseReader.ReadJson<MessagingTracePart>(response.Body) is not { } part
            || part.Rows.Any(static row => row is null)
            || part.UnavailableSources.Any(static source => source is null)
        )
        {
            return MessagingTracePart.Unavailable($"Node {peer.Name} sent an answer this node cannot read.");
        }

        // A store the peer could not read is that peer's store, which may share its name with one of this node's.
        return part with
        {
            UnavailableSources = [.. part.UnavailableSources.Select(source => $"{source} on node {peer.Name}")],
        };
    }

    private ResolveEntry _NewResolveEntry(ResolveKey key, DiscoveredPeer peer, string query, DateTimeOffset now)
    {
        var sequence = Interlocked.Increment(ref _resolveSequence);
        ResolveEntry? entry = null;
        entry = new ResolveEntry(
            new Lazy<Task<IReadOnlyList<DashboardObject>?>>(() => _RunResolveAsync(key, entry!, peer, query)),
            now,
            sequence
        );

        return entry;
    }

    private async Task<IReadOnlyList<DashboardObject>?> _RunResolveAsync(
        ResolveKey key,
        ResolveEntry entry,
        DiscoveredPeer peer,
        string query
    )
    {
        try
        {
            var answer = await _AskResolveAsync(peer, query).ConfigureAwait(false);

            if (answer is null)
            {
                _resolved.TryRemove(new KeyValuePair<ResolveKey, ResolveEntry>(key, entry));
            }

            return answer;
        }
        catch
        {
            _resolved.TryRemove(new KeyValuePair<ResolveKey, ResolveEntry>(key, entry));
            throw;
        }
    }

    // Sent without the operator: the peer's matches do not depend on who asks, so every lookup can share them. The text
    // travels in a POST body so it never sits in a URL or a request log on the peer or a proxy between the nodes.
    private async Task<IReadOnlyList<DashboardObject>?> _AskResolveAsync(DiscoveredPeer peer, string query)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(new PeerResolveBody(query), JsonOptions);

        // A POST waits as long as a write by default; a lookup waits only as long as a read does.
        using var deadline = new CancellationTokenSource(client.ReadTimeout);
        ForwardResponse response;

        try
        {
            response = await _SendAsync(
                    peer,
                    HttpMethod.Post,
                    "/peer/resolve",
                    user: null,
                    operate: false,
                    payload: false,
                    body,
                    deadline.Token
                )
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return null;
        }

        if (
            !response.IsSuccess
            || PeerResponseReader.ReadJson<List<DashboardObject>>(response.Body) is not { } items
            || items.Exists(static item => item is null)
        )
        {
            return null;
        }

        return items;
    }

    private void _TrimResolved(ResolveKey keepKey, DateTimeOffset now)
    {
        _ForgetExpiredResolved(now);

        var excess = _resolved.Count - _MaxResolveEntries;

        if (excess <= 0)
        {
            return;
        }

        var toRemove = _resolved
            .Where(pair => pair.Key != keepKey)
            .OrderBy(static pair => pair.Value.Sequence)
            .Take(Math.Max(excess, _MaxResolveEntries / 8));

        foreach (var pair in toRemove)
        {
            _resolved.TryRemove(pair);
        }
    }

    private void _ForgetExpiredResolved(DateTimeOffset now)
    {
        foreach (var (key, entry) in _resolved)
        {
            if (now - entry.At >= ResolveLifetime)
            {
                _resolved.TryRemove(new KeyValuePair<ResolveKey, ResolveEntry>(key, entry));
            }
        }
    }

    private void _ForgetDepartedAttention(IReadOnlyList<DiscoveredPeer> peers)
    {
        if (_attention.IsEmpty)
        {
            return;
        }

        var active = new HashSet<string>(peers.Select(static peer => peer.Name), StringComparer.Ordinal);

        foreach (var cachedPeer in _attention.Keys)
        {
            if (!active.Contains(cachedPeer))
            {
                _attention.TryRemove(cachedPeer, out _);
            }
        }
    }

    private async Task<(DashboardAttentionAnswer? Answer, string? Unreadable)> _PeerAttentionAsync(
        DiscoveredPeer peer,
        CancellationToken cancellationToken
    )
    {
        var now = timeProvider.GetUtcNow();

        if (_attention.TryGetValue(peer.Name, out var cached) && now - cached.At < AttentionLifetime)
        {
            return (cached.Answer, null);
        }

        var response = await _SendAsync(
                peer,
                HttpMethod.Get,
                "/peer/attention",
                user: null,
                operate: false,
                payload: false,
                json: null,
                cancellationToken
            )
            .ConfigureAwait(false);

        if (!response.IsSuccess)
        {
            // The last answer stays visible while the peer is away; the node-state item says it is stale.
            return (_attention.TryGetValue(peer.Name, out var last) ? last.Answer : null, null);
        }

        var answer = PeerResponseReader.ReadJson<DashboardAttentionAnswer>(response.Body);

        if (
            answer is null
            || answer.Items.Any(static item => item is null)
            || answer.UnavailableSources.Any(static source => source is null)
        )
        {
            return (null, $"Node {peer.Name} sent an answer this node cannot read.");
        }

        if (answer.UnavailableSources.Count == 0)
        {
            _attention[peer.Name] = (answer, now);
        }
        else
        {
            _attention.TryRemove(peer.Name, out _);
        }

        return (answer, null);
    }

    private static DashboardAttentionItem _Label(DashboardAttentionItem item, string node, bool peer)
    {
        return item with
        {
            Id = peer ? node + ":" + item.Id : item.Id,
            GroupKey = peer ? node + ":" + item.GroupKey : item.GroupKey,
            Title = item.Title + " (node " + node + ")",
            GroupFilter =
                peer && item.GroupFilter is { ValueKind: JsonValueKind.Object } filter
                    ? _WithNode(filter, node)
                    : item.GroupFilter,
        };
    }

    // The serving node keeps the group's filter and adds the node, so an Operation over the group runs on that node.
    private static JsonElement _WithNode(JsonElement filter, string node)
    {
        var json = JsonNode.Parse(filter.GetRawText())!.AsObject();
        json["node"] = node;

        return JsonSerializer.SerializeToElement(json, JsonOptions);
    }

    // The peer tells its own streams a purged or deleted row is gone, but its change feed reads only the rows its stores
    // still hold, so this node tells the streams that watch the peer here.
    private void _PublishRemoved(DiscoveredPeer peer, string commandId, IReadOnlyList<DashboardRowResult> rows)
    {
        MessageType type;

        switch (commandId)
        {
            case MessagingCommands.PurgeId:
                type = MessageType.Subscribe;
                break;
            case MessagingCommands.DeleteId:
            case MessagingCommands.RevokeId:
                type = MessageType.Publish;
                break;
            default:
                return;
        }

        foreach (var row in rows)
        {
            if (row.Outcome != DashboardRowOutcome.Done || !MessagingObjectId.TryParse(row.Id, out var id))
            {
                continue;
            }

            var change = MessagingViews.Removed(type, id, MessagingViews.RemovedVersion);
            publisher.Publish(change with { Target = change.Target with { Node = peer.Name } });
        }
    }

    private async Task<DashboardCommandResult> _RunOnPeerAsync(
        DiscoveredPeer peer,
        DashboardCommandRequest request,
        List<string> ids,
        CancellationToken cancellationToken
    )
    {
        // The serving node's shell already checked the confirmation; the peer's shell checks it again on this body.
        var body = JsonSerializer.SerializeToUtf8Bytes(
            new PeerCommandBody(ids, request.Arguments, request.Reason, Confirmed: true, TypedCount: ids.Count),
            JsonOptions
        );
        var response = await _SendAsync(
                peer,
                HttpMethod.Post,
                "/commands/" + Uri.EscapeDataString(request.CommandId),
                request.User,
                operate: true,
                payload: false,
                body,
                cancellationToken
            )
            .ConfigureAwait(false);

        // Whatever the answer, the command may have changed rows the peer's reused lookups show.
        ForgetResolved(peer.Name);

        if (response.IsSuccess)
        {
            var rows = PeerResponseReader.ReadJson<PeerRows>(response.Body);

            if (rows?.Rows is { Count: > 0 } peerRows && peerRows.All(static row => row is { Id.Length: > 0 }))
            {
                _PublishRemoved(peer, request.CommandId, peerRows);

                return new DashboardCommandResult { Rows = peerRows };
            }

            var unreadableReason =
                $"Node {peer.Name} took the command, but its answer cannot be read. Check the node before you send it again.";

            return new DashboardCommandResult
            {
                Rows =
                [
                    .. ids.Select(id => new DashboardRowResult
                    {
                        Id = id,
                        Outcome = DashboardRowOutcome.Failed,
                        Reason = unreadableReason,
                    }),
                ],
            };
        }

        var reason = PeerResponseReader.CommandFailureReason(peer.Name, response);

        if (response.Answered && response.Status == (int)HttpStatusCode.Conflict)
        {
            return new DashboardCommandResult
            {
                Rows =
                [
                    .. ids.Select(id => new DashboardRowResult
                    {
                        Id = id,
                        Outcome = DashboardRowOutcome.Skipped,
                        Reason = reason,
                    }),
                ],
                Refusal = reason,
            };
        }

        // A lost reply or a 5xx may mean the peer already ran the command, so report a failed row, not a refusal.
        var refused = ids.Count == 1 && PeerResponseReader.IsPreMutationRefusal(response);

        return new DashboardCommandResult
        {
            Rows =
            [
                .. ids.Select(id => new DashboardRowResult
                {
                    Id = id,
                    Outcome = DashboardRowOutcome.Failed,
                    Reason = reason,
                }),
            ],
            Refusal = refused ? reason : null,
        };
    }

    private async Task<IReadOnlyList<DashboardCommandAvailability>> _AllowedOnPeerAsync(
        DiscoveredPeer peer,
        List<ObjectRef> targets,
        ClaimsPrincipal user,
        CancellationToken cancellationToken
    )
    {
        var answers = new List<DashboardCommandAvailability>();

        foreach (var kind in targets.GroupBy(static target => target.Kind, StringComparer.Ordinal))
        {
            var query =
                "/peer/allowed?kind="
                + Uri.EscapeDataString(kind.Key)
                + string.Concat(kind.Select(static target => "&id=" + Uri.EscapeDataString(target.Id)));

            // The shell overrides each answer with this node's own refusal for a user who may not operate, so the
            // peer is asked as an operator: it answers what its rows and its own ceiling allow.
            var response = await _SendAsync(
                    peer,
                    HttpMethod.Get,
                    query,
                    user,
                    operate: true,
                    payload: false,
                    json: null,
                    cancellationToken
                )
                .ConfigureAwait(false);

            var peerAnswers = response.IsSuccess
                ? PeerResponseReader.ReadJson<List<DashboardCommandAvailability>>(response.Body)
                : null;

            if (peerAnswers is not null && peerAnswers.TrueForAll(static answer => answer is not null))
            {
                answers.AddRange(peerAnswers);
                continue;
            }

            var reason =
                response.IsSuccess ? $"Node {peer.Name} sent an answer this node cannot read."
                : response.Answered
                    ? PeerResponseReader.Detail(response)
                        ?? $"Node {peer.Name} answered {response.Status.ToString(CultureInfo.InvariantCulture)}"
                : response.State.Describe(peer.Name);

            foreach (var target in kind)
            {
                answers.AddRange(
                    MessagingCommands
                        .All.Where(command => string.Equals(command.ObjectKind, target.Kind, StringComparison.Ordinal))
                        .Select(command => new DashboardCommandAvailability
                        {
                            Target = target,
                            CommandId = command.Id,
                            Allowed = false,
                            DisabledReason = reason,
                        })
                );
            }
        }

        return answers;
    }

    private static T _Read<T>(
        DiscoveredPeer peer,
        ForwardResponse response,
        Func<T, bool>? isValid = null,
        bool isCommand = true
    )
        where T : class
    {
        if (response.IsSuccess)
        {
            if (PeerResponseReader.ReadJson<T>(response.Body) is { } value && (isValid is null || isValid(value)))
            {
                return value;
            }

            throw new PeerUnavailableException(
                $"Node {peer.Name} sent an answer this node cannot read.",
                response.State,
                isPreMutationRefusal: false
            );
        }

        if (response.Answered && response.Status == (int)HttpStatusCode.BadRequest)
        {
#pragma warning disable MA0015 // False positive: the peer refused the caller's request; "request" is the OperationEndpoints contract name, not a parameter of this helper.
            throw new ArgumentException(
                PeerResponseReader.Detail(response) ?? $"Node {peer.Name} refused the request as invalid.",
                "request"
            );
#pragma warning restore MA0015
        }

        var reason =
            isCommand ? PeerResponseReader.CommandFailureReason(peer.Name, response)
            : !response.Answered ? response.State.Describe(peer.Name)
            : PeerResponseReader.Detail(response)
                ?? $"Node {peer.Name} answered {response.Status.ToString(CultureInfo.InvariantCulture)}.";

        throw new PeerUnavailableException(reason, response.State, PeerResponseReader.IsPreMutationRefusal(response));
    }

    // The rule a peer's validation problem names for field, or null when the answer is not one.
    private static string? _Rule(ForwardResponse response, string field)
    {
        if (response.Body.Length == 0)
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(response.Body);

            return
                document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("rules", out var rules)
                && rules.ValueKind == JsonValueKind.Object
                && rules.TryGetProperty(field, out var rule)
                && rule.ValueKind == JsonValueKind.String
                ? rule.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private sealed record PeerRows(IReadOnlyList<DashboardRowResult> Rows);

    private readonly record struct ResolveKey(string Node, string Query);

    private sealed record ResolveEntry(
        Lazy<Task<IReadOnlyList<DashboardObject>?>> Answer,
        DateTimeOffset At,
        long Sequence
    );

    private sealed record PeerCommandBody(
        IReadOnlyList<string> Ids,
        IReadOnlyDictionary<string, JsonElement> Arguments,
        string? Reason,
        bool Confirmed,
        long TypedCount
    );
}

/// <summary>The body of a forwarded Operation scope read, in the shape of a local confirm's body.</summary>
internal sealed record PeerScopeBody(JsonElement Filter);

/// <summary>
/// The body of a forwarded Operation chunk, in the shape of a local chunk's body: <paramref name="Token"/> is the scope
/// the peer signed.
/// </summary>
internal sealed record PeerChunkBody(
    string Token,
    string? Cursor,
    IReadOnlyDictionary<string, JsonElement>? Arguments,
    string? Reason
);
