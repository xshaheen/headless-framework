// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using System.Net;
using System.Security.Claims;
using Headless.Dashboard;
using Headless.Jobs.Temps;

namespace Headless.Jobs;

/// <summary>
/// Forwards Jobs dashboard scheduler reads and start/stop commands to another node through the shell's
/// <see cref="ForwardingClient"/> and <see cref="PeerDirectory"/>.
/// </summary>
/// <remarks>
/// A call that is itself forwarded is always served locally: a peer never forwards again, so two nodes cannot loop.
/// A peer that cannot be reached is reported as <see cref="UnknownState"/> with a reason; it never reports running or
/// stopped.
/// </remarks>
internal sealed class JobsForwarding(PeerDirectory directory, ForwardingClient client)
{
    public const string RunningState = "Running";
    public const string StoppedState = "Stopped";
    public const string UnknownState = "Unknown";

    public const string ForwardingDisabledReason = "Node forwarding is not configured.";
    public const string PeerNotDiscoveredReason = "Peer is not listed by node discovery.";
    public const string ForwardedHopReason = "Forwarded calls do not hop again.";
    public const string SchedulerNotHostedReason = "This node does not run the job scheduler.";

    private static readonly JsonSerializerOptions _JsonOptions = CommandEndpoints.JsonOptions;

    public bool IsEnabled => directory.IsEnabled;

    /// <summary>Returns whether the request reached this node from another node.</summary>
    public static bool IsForwarded(ClaimsPrincipal? user) => DashboardForwarding.IsForwarded(user);

    /// <summary>
    /// Extracts the Coordination node id from a Jobs node identity (<c>node@incarnation</c> -> <c>node</c>).
    /// When the identity has no incarnation suffix, returns it as-is.
    /// </summary>
    public static string NodeIdOf(string identity)
    {
        var at = identity.IndexOf('@', StringComparison.Ordinal);

        return at >= 0 ? identity[..at] : identity;
    }

    /// <summary>Returns whether this host runs the scheduler loop at all.</summary>
    /// <remarks>
    /// A host registered without background services gets a no-op scheduler: it reports not running and its start does
    /// nothing, so showing it as stopped would offer a start that cannot work.
    /// </remarks>
    public static bool RunsScheduler(IJobsHostScheduler scheduler) => scheduler is not NoOpJobsHostScheduler;

    /// <summary>Returns this host's own scheduler state and, when it is unknown, the reason.</summary>
    public static (string State, string? Reason) LocalState(IJobsHostScheduler scheduler)
    {
        if (!RunsScheduler(scheduler))
        {
            return (UnknownState, SchedulerNotHostedReason);
        }

        return (scheduler.IsRunning ? RunningState : StoppedState, null);
    }

    /// <summary>Reads a peer's scheduler state over the signed peer endpoint.</summary>
    public async Task<(string State, string? Reason)> GetPeerSchedulerStateAsync(
        string peerIdentity,
        string localNodeId,
        ClaimsPrincipal? user,
        CancellationToken cancellationToken
    )
    {
        if (IsForwarded(user))
        {
            return (UnknownState, ForwardedHopReason);
        }

        if (!IsEnabled)
        {
            return (UnknownState, ForwardingDisabledReason);
        }

        var peerName = NodeIdOf(peerIdentity);
        var peer = await directory.FindAsync(peerName, cancellationToken).ConfigureAwait(false);

        if (peer is null)
        {
            return (UnknownState, PeerNotDiscoveredReason);
        }

        var response = await client
            .SendAsync(
                peer,
                JobsDashboardOptions.ModuleId,
                localNodeId,
                HttpMethod.Get,
                "/peer/scheduler",
                user: null,
                operate: false,
                payload: false,
                json: null,
                cancellationToken
            )
            .ConfigureAwait(false);

        if (!response.IsSuccess)
        {
            var reason = response.Answered
                ? $"Node {peer.Name} answered {response.Status.ToString(CultureInfo.InvariantCulture)}."
                : response.State.Describe(peer.Name);

            return (UnknownState, reason);
        }

        var payload = _ReadPeerJson(response.Body, static body =>
            JsonSerializer.Deserialize(body, JobsDashboardJsonContext.Default.JobsPeerSchedulerState)
        );

        if (payload is null)
        {
            return (UnknownState, $"Node {peer.Name} sent an answer this node cannot read.");
        }

        if (!payload.RunsScheduler)
        {
            return (UnknownState, SchedulerNotHostedReason);
        }

        return (payload.IsRunning ? RunningState : StoppedState, null);
    }

    /// <summary>Forwards a single-node scheduler command to the peer's shell command endpoint.</summary>
    public async Task<(DashboardRowResult Row, bool Refused)> ExecuteOnPeerAsync(
        string peerIdentity,
        string localNodeId,
        DashboardCommandRequest request,
        CancellationToken cancellationToken
    )
    {
        if (!IsEnabled)
        {
            return (
                new DashboardRowResult
                {
                    Id = peerIdentity,
                    Outcome = DashboardRowOutcome.Failed,
                    Reason = ForwardingDisabledReason,
                },
                Refused: true
            );
        }

        var peerName = NodeIdOf(peerIdentity);
        var peer = await directory.FindAsync(peerName, cancellationToken).ConfigureAwait(false);

        if (peer is null)
        {
            return (
                new DashboardRowResult
                {
                    Id = peerIdentity,
                    Outcome = DashboardRowOutcome.Failed,
                    Reason = PeerNotDiscoveredReason,
                },
                Refused: true
            );
        }

        // The serving node's shell already checked the confirmation; the peer's shell checks it again on this body.
        var body = JsonSerializer.SerializeToUtf8Bytes(
            new PeerCommandBody([peerIdentity], request.Arguments, request.Reason, Confirmed: true, TypedCount: 1),
            _JsonOptions
        );

        var response = await client
            .SendAsync(
                peer,
                JobsDashboardOptions.ModuleId,
                localNodeId,
                HttpMethod.Post,
                "/commands/" + Uri.EscapeDataString(request.CommandId),
                request.User,
                operate: true,
                payload: false,
                body,
                cancellationToken
            )
            .ConfigureAwait(false);

        if (response.IsSuccess)
        {
            var rows = _ReadPeerJson(response.Body, static payload =>
                JsonSerializer.Deserialize<PeerRows>(payload, _JsonOptions)
            );

            if (rows?.Rows is [{ } first, ..])
            {
                return (first, Refused: false);
            }

            return (
                new DashboardRowResult
                {
                    Id = peerIdentity,
                    Outcome = DashboardRowOutcome.Failed,
                    Reason =
                        $"Node {peer.Name} took the command, but its answer cannot be read. Check the node before you send it again.",
                },
                Refused: false
            );
        }

        var reason = response.Answered
            ? _Detail(response)
                ?? $"Node {peer.Name} refused the command ({response.Status.ToString(CultureInfo.InvariantCulture)})."
            : response.State.Describe(peer.Name);

        var outcome =
            response.Answered && response.Status == (int)HttpStatusCode.Conflict
                ? DashboardRowOutcome.Skipped
                : DashboardRowOutcome.Failed;

        // A lost reply may mean the peer already ran the command, so report a failed row rather than a refusal.
        var refused = response.State != PeerState.NotAnswering;

        return (
            new DashboardRowResult
            {
                Id = peerIdentity,
                Outcome = outcome,
                Reason = reason,
            },
            Refused: refused
        );
    }

    // A proxy in front of the peer can answer 200 with a page of its own instead of the expected JSON payload.
    private static T? _ReadPeerJson<T>(byte[] body, Func<byte[], T?> deserialize)
    {
        if (body.Length == 0)
        {
            return default;
        }

        try
        {
            return deserialize(body);
        }
        catch (JsonException)
        {
            return default;
        }
    }

    private static string? _Detail(ForwardResponse response)
    {
        if (response.Body.Length == 0)
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(response.Body);

            if (
                document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("detail", out var detail)
                && detail.ValueKind == JsonValueKind.String
            )
            {
                return detail.GetString();
            }
        }
        catch (JsonException)
        {
            // Non-JSON error body from peer; fall back to status code message.
        }

        return null;
    }

    private sealed record PeerCommandBody(
        IReadOnlyList<string> Ids,
        IReadOnlyDictionary<string, JsonElement> Arguments,
        string? Reason,
        bool Confirmed,
        int TypedCount
    );

    private sealed record PeerRows(IReadOnlyList<DashboardRowResult> Rows);
}
