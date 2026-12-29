// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using Headless.Coordination;
using Headless.Dashboard;
using Headless.Jobs;
using Headless.Jobs.Temps;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Time.Testing;

namespace Tests.Dashboard;

public sealed class JobsSchedulerControlTests : TestBase
{
    private const string _ForwardingSecret = "test-forwarding-secret-at-least-32-bytes-long!";

    [Fact]
    public async Task local_node_reports_running_and_can_stop_and_start_with_operator_log()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 11, 5, 10, 0, 0, TimeSpan.Zero));
        var log = new RecordingOperatorLog();
        var scheduler = new FakeHostScheduler(isRunning: true);

        await using var app = await JobsDashboardHttpHost.StartAsync(time, log, AbortToken, configure: services =>
            services.Replace(ServiceDescriptor.Singleton<IJobsHostScheduler>(scheduler))
        );

        using var client = JobsDashboardHttpHost.Client(app);
        var cookie = await JobsDashboardHttpHost.SignInAsync(client, "ops", AbortToken);

        // Initial state is Running.
        var nodes = await _GetNodesAsync(client, cookie, AbortToken);
        var local = nodes.Single();
        local.GetProperty("isLocal").GetBoolean().Should().BeTrue();
        local.GetProperty("schedulerState").GetString().Should().Be("Running");
        local.TryGetProperty("schedulerStateReason", out _).Should().BeFalse();

        var identity = local.GetProperty("identity").GetString()!;

        // Allowed commands while running: stop allowed, start refused.
        using var allowedRunning = await JobsDashboardHttpHost.GetAsync(
            client,
            $"{JobsDashboardHttpHost.Commands}/allowed?kind=node&id={Uri.EscapeDataString(identity)}",
            cookie,
            AbortToken
        );
        allowedRunning.StatusCode.Should().Be(HttpStatusCode.OK);
        var allowedRunningJson = await JobsDashboardHttpHost.ReadAsync(allowedRunning, AbortToken);
        var runningCommands = allowedRunningJson
            .GetProperty("objects")[0]
            .GetProperty("commands")
            .EnumerateArray()
            .ToArray();
        runningCommands
            .Single(c =>
                string.Equals(c.GetProperty("id").GetString(), "jobs.stop-scheduler", StringComparison.Ordinal)
            )
            .GetProperty("allowed")
            .GetBoolean()
            .Should()
            .BeTrue();
        runningCommands
            .Single(c =>
                string.Equals(c.GetProperty("id").GetString(), "jobs.start-scheduler", StringComparison.Ordinal)
            )
            .GetProperty("allowed")
            .GetBoolean()
            .Should()
            .BeFalse();

        // Stop the local scheduler.
        using var stopResponse = await JobsDashboardHttpHost.PostAsync(
            client,
            $"{JobsDashboardHttpHost.Commands}/jobs.stop-scheduler",
            new
            {
                ids = new[] { identity },
                reason = "maintenance window",
                confirmed = true,
            },
            cookie,
            AbortToken
        );
        stopResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        scheduler.IsRunning.Should().BeFalse();
        scheduler.StopCount.Should().Be(1);
        log.Entries.Should().ContainSingle(e => e.CommandId == "jobs.stop-scheduler");

        // Now GET /nodes shows Stopped.
        nodes = await _GetNodesAsync(client, cookie, AbortToken);
        nodes.Single().GetProperty("schedulerState").GetString().Should().Be("Stopped");

        // Stopping again refuses with 409 Conflict.
        using var secondStop = await JobsDashboardHttpHost.PostAsync(
            client,
            $"{JobsDashboardHttpHost.Commands}/jobs.stop-scheduler",
            new
            {
                ids = new[] { identity },
                reason = "duplicate stop",
                confirmed = true,
            },
            cookie,
            AbortToken
        );
        secondStop.StatusCode.Should().Be(HttpStatusCode.Conflict);

        // Start after stop.
        using var startResponse = await JobsDashboardHttpHost.PostAsync(
            client,
            $"{JobsDashboardHttpHost.Commands}/jobs.start-scheduler",
            new
            {
                ids = new[] { identity },
                reason = "maintenance complete",
                confirmed = true,
            },
            cookie,
            AbortToken
        );
        startResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        scheduler.IsRunning.Should().BeTrue();
        scheduler.StartCount.Should().Be(1);
        log.Entries.Should().Contain(e => e.CommandId == "jobs.start-scheduler");

        // Now GET /nodes shows Running again.
        nodes = await _GetNodesAsync(client, cookie, AbortToken);
        nodes.Single().GetProperty("schedulerState").GetString().Should().Be("Running");
    }

    [Fact]
    public async Task manual_start_host_shows_stopped_and_can_be_started()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 11, 5, 10, 0, 0, TimeSpan.Zero));
        var log = new RecordingOperatorLog();

        await using var app = await JobsDashboardHttpHost.StartAsync(
            time,
            log,
            AbortToken,
            addJobs: false,
            configure: services =>
                services.AddHeadlessJobs(jobs =>
                    jobs.AddModule<DashboardTestJobs>()
                        .ConfigureScheduler(options => options.StartMode = JobsStartMode.Manual)
                )
        );

        using var client = JobsDashboardHttpHost.Client(app);
        var cookie = await JobsDashboardHttpHost.SignInAsync(client, "ops", AbortToken);

        var nodes = await _GetNodesAsync(client, cookie, AbortToken);
        var local = nodes.Single();
        local.GetProperty("schedulerState").GetString().Should().Be("Stopped");

        var identity = local.GetProperty("identity").GetString()!;

        using var startResponse = await JobsDashboardHttpHost.PostAsync(
            client,
            $"{JobsDashboardHttpHost.Commands}/jobs.start-scheduler",
            new
            {
                ids = new[] { identity },
                reason = "manual start",
                confirmed = true,
            },
            cookie,
            AbortToken
        );
        startResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        nodes = await _GetNodesAsync(client, cookie, AbortToken);
        nodes.Single().GetProperty("schedulerState").GetString().Should().Be("Running");
    }

    [Fact]
    public async Task host_without_scheduler_shows_unknown_and_refuses_start_and_stop()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 11, 5, 10, 0, 0, TimeSpan.Zero));
        var log = new RecordingOperatorLog();

        await using var app = await JobsDashboardHttpHost.StartAsync(time, log, AbortToken, configure: services =>
            services.Replace(ServiceDescriptor.Singleton<IJobsHostScheduler>(new NoOpJobsHostScheduler()))
        );

        using var client = JobsDashboardHttpHost.Client(app);
        var cookie = await JobsDashboardHttpHost.SignInAsync(client, "ops", AbortToken);

        var local = (await _GetNodesAsync(client, cookie, AbortToken)).Single();
        local.GetProperty("schedulerState").GetString().Should().Be("Unknown");
        local.GetProperty("schedulerStateReason").GetString().Should().Be("This node does not run the job scheduler.");

        var identity = local.GetProperty("identity").GetString()!;

        foreach (var command in new[] { "jobs.start-scheduler", "jobs.stop-scheduler" })
        {
            using var response = await JobsDashboardHttpHost.PostAsync(
                client,
                $"{JobsDashboardHttpHost.Commands}/{command}",
                new
                {
                    ids = new[] { identity },
                    reason = "no scheduler here",
                    confirmed = true,
                },
                cookie,
                AbortToken
            );
            response.StatusCode.Should().Be(HttpStatusCode.Conflict, because: command);
        }

        log.Entries.Should().BeEmpty();
    }

    [Fact]
    public async Task peer_without_scheduler_shows_unknown_with_its_reason()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 11, 5, 10, 0, 0, TimeSpan.Zero));
        var idA = new NodeIdentity(new NodeId("node-a"), new NodeIncarnation(1));
        var idB = new NodeIdentity(new NodeId("node-b"), new NodeIncarnation(2));

        await using var appB = await _StartForwardingNodeAsync(
            time,
            new RecordingOperatorLog(),
            new NoOpJobsHostScheduler(),
            _CreateMembership(idB, [idA, idB]),
            discovery: new StaticDiscoveryProvider([]),
            peerHandler: null,
            AbortToken
        );

        await using var appA = await _StartForwardingNodeAsync(
            time,
            new RecordingOperatorLog(),
            new FakeHostScheduler(isRunning: true),
            _CreateMembership(idA, [idA, idB]),
            discovery: new StaticDiscoveryProvider([
                new DashboardNode
                {
                    Id = "node-b",
                    Name = "node-b",
                    Address = "https://node-b.local",
                    Port = 443,
                    Tags = string.Empty,
                },
            ]),
            peerHandler: appB.GetTestServer().CreateHandler(),
            AbortToken
        );

        using var clientA = JobsDashboardHttpHost.Client(appA);
        var cookieA = await JobsDashboardHttpHost.SignInAsync(clientA, "ops", AbortToken);

        var peerRow = (await _GetNodesAsync(clientA, cookieA, AbortToken)).Single(n =>
            string.Equals(n.GetProperty("identity").GetString(), idB.ToString(), StringComparison.Ordinal)
        );
        peerRow.GetProperty("schedulerState").GetString().Should().Be("Unknown");
        peerRow
            .GetProperty("schedulerStateReason")
            .GetString()
            .Should()
            .Be("This node does not run the job scheduler.");
    }

    [Fact]
    public async Task viewer_cannot_stop_or_start_scheduler_while_operator_can()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 11, 5, 10, 0, 0, TimeSpan.Zero));
        var log = new RecordingOperatorLog();
        var scheduler = new FakeHostScheduler(isRunning: true);

        await using var app = await JobsDashboardHttpHost.StartAsync(time, log, AbortToken, configure: services =>
            services.Replace(ServiceDescriptor.Singleton<IJobsHostScheduler>(scheduler))
        );

        using var client = JobsDashboardHttpHost.Client(app);
        var viewerCookie = await JobsDashboardHttpHost.SignInAsync(client, "viewer", AbortToken);

        var nodes = await _GetNodesAsync(client, viewerCookie, AbortToken);
        var identity = nodes.Single().GetProperty("identity").GetString()!;

        using var viewerStop = await JobsDashboardHttpHost.PostAsync(
            client,
            $"{JobsDashboardHttpHost.Commands}/jobs.stop-scheduler",
            new
            {
                ids = new[] { identity },
                reason = "viewer attempt",
                confirmed = true,
            },
            viewerCookie,
            AbortToken
        );
        viewerStop.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        scheduler.IsRunning.Should().BeTrue();
        log.Entries.Should().BeEmpty();

        // Direct call to peer endpoint by signed-in user returns 404.
        using var peerDirect = await JobsDashboardHttpHost.GetAsync(
            client,
            $"{JobsDashboardHttpHost.Api}/peer/scheduler",
            viewerCookie,
            AbortToken
        );
        peerDirect.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task peer_shows_unknown_with_reason_when_forwarding_is_off_while_local_still_works()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 11, 5, 10, 0, 0, TimeSpan.Zero));
        var log = new RecordingOperatorLog();
        var scheduler = new FakeHostScheduler(isRunning: true);
        var localId = new NodeIdentity(new NodeId("node-a"), new NodeIncarnation(1));
        var peerId = new NodeIdentity(new NodeId("node-b"), new NodeIncarnation(2));
        var membership = _CreateMembership(localId, [localId, peerId]);

        await using var app = await JobsDashboardHttpHost.StartAsync(time, log, AbortToken, configure: services =>
        {
            services.Replace(ServiceDescriptor.Singleton<IJobsHostScheduler>(scheduler));
            services.Replace(ServiceDescriptor.Singleton<INodeMembership>(membership));
        });

        using var client = JobsDashboardHttpHost.Client(app);
        var cookie = await JobsDashboardHttpHost.SignInAsync(client, "ops", AbortToken);

        var nodes = await _GetNodesAsync(client, cookie, AbortToken);
        nodes.Should().HaveCount(2);

        var local = nodes.Single(n => n.GetProperty("isLocal").GetBoolean());
        local.GetProperty("schedulerState").GetString().Should().Be("Running");

        var peer = nodes.Single(n => !n.GetProperty("isLocal").GetBoolean());
        peer.GetProperty("schedulerState").GetString().Should().Be("Unknown");
        peer.GetProperty("schedulerStateReason").GetString().Should().Be("Node forwarding is not configured.");

        // Command on peer is refused.
        using var peerStop = await JobsDashboardHttpHost.PostAsync(
            client,
            $"{JobsDashboardHttpHost.Commands}/jobs.stop-scheduler",
            new
            {
                ids = new[] { peerId.ToString() },
                reason = "stop peer without forwarding",
                confirmed = true,
            },
            cookie,
            AbortToken
        );
        peerStop.StatusCode.Should().Be(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task forwarding_reads_and_controls_peer_scheduler_using_node_id()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 11, 5, 10, 0, 0, TimeSpan.Zero));
        var logA = new RecordingOperatorLog();
        var logB = new RecordingOperatorLog();
        var schedulerA = new FakeHostScheduler(isRunning: true);
        var schedulerB = new FakeHostScheduler(isRunning: true);

        var idA = new NodeIdentity(new NodeId("node-a"), new NodeIncarnation(1));
        var idB = new NodeIdentity(new NodeId("node-b"), new NodeIncarnation(2));
        var membershipA = _CreateMembership(idA, [idA, idB]);
        var membershipB = _CreateMembership(idB, [idA, idB]);

        await using var appB = await _StartForwardingNodeAsync(
            time,
            logB,
            schedulerB,
            membershipB,
            discovery: new StaticDiscoveryProvider([]),
            peerHandler: null,
            AbortToken
        );

        var peerDiscovery = new StaticDiscoveryProvider([
            new DashboardNode
            {
                Id = "node-b",
                Name = "node-b",
                Address = "https://node-b.local",
                Port = 443,
                Tags = string.Empty,
            },
        ]);

        await using var appA = await _StartForwardingNodeAsync(
            time,
            logA,
            schedulerA,
            membershipA,
            discovery: peerDiscovery,
            peerHandler: appB.GetTestServer().CreateHandler(),
            AbortToken
        );

        using var clientA = JobsDashboardHttpHost.Client(appA);
        var cookieA = await JobsDashboardHttpHost.SignInAsync(clientA, "ops", AbortToken);

        // Node A reads both local and peer scheduler states.
        var nodes = await _GetNodesAsync(clientA, cookieA, AbortToken);
        var peerRow = nodes.Single(n =>
            string.Equals(n.GetProperty("identity").GetString(), idB.ToString(), StringComparison.Ordinal)
        );
        var reason = peerRow.TryGetProperty("schedulerStateReason", out var reasonElement)
            ? reasonElement.GetString()
            : null;
        peerRow.GetProperty("schedulerState").GetString().Should().Be("Running", because: reason ?? "no reason");

        // Stop peer B from node A.
        using var stopPeer = await JobsDashboardHttpHost.PostAsync(
            clientA,
            $"{JobsDashboardHttpHost.Commands}/jobs.stop-scheduler",
            new
            {
                ids = new[] { idB.ToString() },
                reason = "drain node-b",
                confirmed = true,
            },
            cookieA,
            AbortToken
        );
        stopPeer.StatusCode.Should().Be(HttpStatusCode.OK);
        schedulerA.IsRunning.Should().BeTrue();
        schedulerB.IsRunning.Should().BeFalse();
        logA.Entries.Should().ContainSingle(e => e.CommandId == "jobs.stop-scheduler");
        logB.Entries.Should().ContainSingle(e => e.CommandId == "jobs.stop-scheduler");

        // Node A now sees node B as Stopped.
        nodes = await _GetNodesAsync(clientA, cookieA, AbortToken);
        peerRow = nodes.Single(n =>
            string.Equals(n.GetProperty("identity").GetString(), idB.ToString(), StringComparison.Ordinal)
        );
        peerRow.GetProperty("schedulerState").GetString().Should().Be("Stopped");

        // Start peer B again from node A.
        using var startPeer = await JobsDashboardHttpHost.PostAsync(
            clientA,
            $"{JobsDashboardHttpHost.Commands}/jobs.start-scheduler",
            new
            {
                ids = new[] { idB.ToString() },
                reason = "resume node-b",
                confirmed = true,
            },
            cookieA,
            AbortToken
        );
        startPeer.StatusCode.Should().Be(HttpStatusCode.OK);
        schedulerB.IsRunning.Should().BeTrue();
    }

    [Fact]
    public async Task forwarding_admits_jobs_peer_when_membership_identity_arrives_after_start_and_during_rejoin()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 11, 5, 10, 0, 0, TimeSpan.Zero));
        var logA = new RecordingOperatorLog();
        var logB = new RecordingOperatorLog();
        var schedulerA = new FakeHostScheduler(isRunning: true);
        var schedulerB = new FakeHostScheduler(isRunning: true);

        var idA = new NodeIdentity(new NodeId("node-a"), new NodeIncarnation(1));
        var idB = new NodeIdentity(new NodeId("node-b"), new NodeIncarnation(2));
        var membershipA = _CreateMembership(idA, [idA, idB]);

        NodeIdentity? liveIdB = null;
        var membershipB = Substitute.For<INodeMembership>();
        membershipB.Identity.Returns(_ => liveIdB);
        membershipB.ClusterName.Returns("test-cluster");
        membershipB
            .GetLivenessSnapshotAsync(Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult<IReadOnlyList<NodeLivenessSnapshot>>([]));

        await using var appB = await _StartForwardingNodeAsync(
            time,
            logB,
            schedulerB,
            membershipB,
            discovery: new StaticDiscoveryProvider([]),
            peerHandler: null,
            AbortToken
        );

        // Membership registers after startup (after PeerDirectory and JobsModule were constructed).
        liveIdB = idB;

        var peerDiscovery = new StaticDiscoveryProvider([
            new DashboardNode
            {
                Id = "node-b",
                Name = "node-b",
                Address = "https://node-b.local",
                Port = 443,
                Tags = string.Empty,
            },
        ]);

        await using var appA = await _StartForwardingNodeAsync(
            time,
            logA,
            schedulerA,
            membershipA,
            discovery: peerDiscovery,
            peerHandler: appB.GetTestServer().CreateHandler(),
            AbortToken
        );

        using var clientA = JobsDashboardHttpHost.Client(appA);
        var cookieA = await JobsDashboardHttpHost.SignInAsync(clientA, "ops", AbortToken);

        var nodes = await _GetNodesAsync(clientA, cookieA, AbortToken);
        var peerRow = nodes.Single(n =>
            string.Equals(n.GetProperty("identity").GetString(), idB.ToString(), StringComparison.Ordinal)
        );
        peerRow.GetProperty("schedulerState").GetString().Should().Be("Running");

        // During a membership lapse (Identity returns null), node B still recognizes its last seen node id.
        liveIdB = null;
        nodes = await _GetNodesAsync(clientA, cookieA, AbortToken);
        peerRow = nodes.Single(n =>
            string.Equals(n.GetProperty("identity").GetString(), idB.ToString(), StringComparison.Ordinal)
        );
        peerRow.GetProperty("schedulerState").GetString().Should().Be("Running");
    }

    [Fact]
    public async Task unreachable_peer_shows_unknown_and_reports_failed_row_without_refusal()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 11, 5, 10, 0, 0, TimeSpan.Zero));
        var logA = new RecordingOperatorLog();
        var schedulerA = new FakeHostScheduler(isRunning: true);

        var idA = new NodeIdentity(new NodeId("node-a"), new NodeIncarnation(1));
        var idB = new NodeIdentity(new NodeId("node-b"), new NodeIncarnation(2));
        var membershipA = _CreateMembership(idA, [idA, idB]);
        var peerDiscovery = new StaticDiscoveryProvider([
            new DashboardNode
            {
                Id = "node-b",
                Name = "node-b",
                Address = "https://node-b.local",
                Port = 443,
                Tags = string.Empty,
            },
        ]);

        using var failingHandler = new FailingHttpMessageHandler();
        await using var appA = await _StartForwardingNodeAsync(
            time,
            logA,
            schedulerA,
            membershipA,
            discovery: peerDiscovery,
            peerHandler: failingHandler,
            AbortToken
        );

        using var clientA = JobsDashboardHttpHost.Client(appA);
        var cookieA = await JobsDashboardHttpHost.SignInAsync(clientA, "ops", AbortToken);

        var nodes = await _GetNodesAsync(clientA, cookieA, AbortToken);
        var peerRow = nodes.Single(n =>
            string.Equals(n.GetProperty("identity").GetString(), idB.ToString(), StringComparison.Ordinal)
        );
        peerRow.GetProperty("schedulerState").GetString().Should().Be("Unknown");
        peerRow.GetProperty("schedulerStateReason").GetString().Should().NotBeNullOrWhiteSpace();

        using var stopPeer = await JobsDashboardHttpHost.PostAsync(
            clientA,
            $"{JobsDashboardHttpHost.Commands}/jobs.stop-scheduler",
            new
            {
                ids = new[] { idB.ToString() },
                reason = "stop unreachable peer",
                confirmed = true,
            },
            cookieA,
            AbortToken
        );
        stopPeer.StatusCode.Should().Be(HttpStatusCode.OK);
        var stopBody = await JobsDashboardHttpHost.ReadAsync(stopPeer, AbortToken);
        var row = stopBody.GetProperty("rows").EnumerateArray().Single();
        row.GetProperty("outcome").GetString().Should().Be("failed");
        row.GetProperty("reason").GetString().Should().NotBeNullOrWhiteSpace();
        logA.Entries.Should().ContainSingle(e => e.CommandId == "jobs.stop-scheduler");
    }

    [Fact]
    public async Task peer_returning_html_keeps_nodes_available_and_reports_unknown_with_reason()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 11, 5, 10, 0, 0, TimeSpan.Zero));
        var logA = new RecordingOperatorLog();
        var schedulerA = new FakeHostScheduler(isRunning: true);

        var idA = new NodeIdentity(new NodeId("node-a"), new NodeIncarnation(1));
        var idB = new NodeIdentity(new NodeId("node-b"), new NodeIncarnation(2));
        var membershipA = _CreateMembership(idA, [idA, idB]);
        var peerDiscovery = new StaticDiscoveryProvider([
            new DashboardNode
            {
                Id = "node-b",
                Name = "node-b",
                Address = "https://node-b.local",
                Port = 443,
                Tags = string.Empty,
            },
        ]);

        using var htmlHandler = new StaticResponseHttpMessageHandler(
            HttpStatusCode.OK,
            "<html><body>Proxy maintenance page</body></html>",
            "text/html"
        );
        await using var appA = await _StartForwardingNodeAsync(
            time,
            logA,
            schedulerA,
            membershipA,
            discovery: peerDiscovery,
            peerHandler: htmlHandler,
            AbortToken
        );

        using var clientA = JobsDashboardHttpHost.Client(appA);
        var cookieA = await JobsDashboardHttpHost.SignInAsync(clientA, "ops", AbortToken);

        var nodes = await _GetNodesAsync(clientA, cookieA, AbortToken);
        nodes.Should().HaveCount(2);

        var localRow = nodes.Single(n => n.GetProperty("isLocal").GetBoolean());
        localRow.GetProperty("schedulerState").GetString().Should().Be("Running");

        var peerRow = nodes.Single(n =>
            string.Equals(n.GetProperty("identity").GetString(), idB.ToString(), StringComparison.Ordinal)
        );
        peerRow.GetProperty("schedulerState").GetString().Should().Be("Unknown");
        var reason = peerRow.GetProperty("schedulerStateReason").GetString();
        reason.Should().Contain("node-b").And.Contain("cannot read").And.NotContain("not answering");

        using var allowed = await JobsDashboardHttpHost.GetAsync(
            clientA,
            $"{JobsDashboardHttpHost.Commands}/allowed?kind=node&id={Uri.EscapeDataString(idB.ToString())}",
            cookieA,
            AbortToken
        );
        allowed.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData("<html><body>Proxy page</body></html>", "text/html")]
    [InlineData("{}", "application/json")]
    [InlineData("{\"rows\":null}", "application/json")]
    [InlineData("{\"rows\":[]}", "application/json")]
    [InlineData("{\"rows\":[null]}", "application/json")]
    [InlineData("{\"rows\":[{\"id\":null,\"outcome\":\"done\"}]}", "application/json")]
    [InlineData("{\"rows\":[{\"id\":\"\",\"outcome\":\"done\"}]}", "application/json")]
    public async Task peer_returning_unreadable_or_empty_200_reports_failed_row_without_refusal(
        string responseBody,
        string mediaType
    )
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 11, 5, 10, 0, 0, TimeSpan.Zero));
        var logA = new RecordingOperatorLog();
        var schedulerA = new FakeHostScheduler(isRunning: true);

        var idA = new NodeIdentity(new NodeId("node-a"), new NodeIncarnation(1));
        var idB = new NodeIdentity(new NodeId("node-b"), new NodeIncarnation(2));
        var membershipA = _CreateMembership(idA, [idA, idB]);
        var peerDiscovery = new StaticDiscoveryProvider([
            new DashboardNode
            {
                Id = "node-b",
                Name = "node-b",
                Address = "https://node-b.local",
                Port = 443,
                Tags = string.Empty,
            },
        ]);

        using var handler = new StaticResponseHttpMessageHandler(HttpStatusCode.OK, responseBody, mediaType);
        await using var appA = await _StartForwardingNodeAsync(
            time,
            logA,
            schedulerA,
            membershipA,
            discovery: peerDiscovery,
            peerHandler: handler,
            AbortToken
        );

        using var clientA = JobsDashboardHttpHost.Client(appA);
        var cookieA = await JobsDashboardHttpHost.SignInAsync(clientA, "ops", AbortToken);

        using var stopPeer = await JobsDashboardHttpHost.PostAsync(
            clientA,
            $"{JobsDashboardHttpHost.Commands}/jobs.stop-scheduler",
            new
            {
                ids = new[] { idB.ToString() },
                reason = "stop peer with unreadable reply",
                confirmed = true,
            },
            cookieA,
            AbortToken
        );
        stopPeer.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await JobsDashboardHttpHost.ReadAsync(stopPeer, AbortToken);
        var row = body.GetProperty("rows").EnumerateArray().Single();
        row.GetProperty("outcome").GetString().Should().Be("failed");
        row.GetProperty("reason").GetString().Should().Contain("node-b").And.Contain("cannot be read");
        logA.Entries.Should().ContainSingle(e => e.CommandId == "jobs.stop-scheduler");
    }

    [Fact]
    public async Task peer_returning_conflict_remains_a_refusal_without_operator_log_entry()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 11, 5, 10, 0, 0, TimeSpan.Zero));
        var logA = new RecordingOperatorLog();
        var schedulerA = new FakeHostScheduler(isRunning: true);

        var idA = new NodeIdentity(new NodeId("node-a"), new NodeIncarnation(1));
        var idB = new NodeIdentity(new NodeId("node-b"), new NodeIncarnation(2));
        var membershipA = _CreateMembership(idA, [idA, idB]);
        var peerDiscovery = new StaticDiscoveryProvider([
            new DashboardNode
            {
                Id = "node-b",
                Name = "node-b",
                Address = "https://node-b.local",
                Port = 443,
                Tags = string.Empty,
            },
        ]);

        using var conflictHandler = new StaticResponseHttpMessageHandler(
            HttpStatusCode.Conflict,
            "{\"detail\":\"Scheduler is already stopped.\"}",
            "application/json"
        );
        await using var appA = await _StartForwardingNodeAsync(
            time,
            logA,
            schedulerA,
            membershipA,
            discovery: peerDiscovery,
            peerHandler: conflictHandler,
            AbortToken
        );

        using var clientA = JobsDashboardHttpHost.Client(appA);
        var cookieA = await JobsDashboardHttpHost.SignInAsync(clientA, "ops", AbortToken);

        using var stopPeer = await JobsDashboardHttpHost.PostAsync(
            clientA,
            $"{JobsDashboardHttpHost.Commands}/jobs.stop-scheduler",
            new
            {
                ids = new[] { idB.ToString() },
                reason = "duplicate stop on peer",
                confirmed = true,
            },
            cookieA,
            AbortToken
        );
        stopPeer.StatusCode.Should().Be(HttpStatusCode.Conflict);
        logA.Entries.Should().BeEmpty();
    }

    [Theory]
    [InlineData("{\"detail\":\"Internal error after stop.\"}", "Internal error after stop.")]
    [InlineData("", "Node node-b failed to run the command (500).")]
    public async Task peer_returning_500_reports_failed_row_and_logs_operator_entry(
        string responseBody,
        string expectedReason
    )
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 11, 5, 10, 0, 0, TimeSpan.Zero));
        var logA = new RecordingOperatorLog();
        var schedulerA = new FakeHostScheduler(isRunning: true);

        var idA = new NodeIdentity(new NodeId("node-a"), new NodeIncarnation(1));
        var idB = new NodeIdentity(new NodeId("node-b"), new NodeIncarnation(2));
        var membershipA = _CreateMembership(idA, [idA, idB]);
        var peerDiscovery = new StaticDiscoveryProvider([
            new DashboardNode
            {
                Id = "node-b",
                Name = "node-b",
                Address = "https://node-b.local",
                Port = 443,
                Tags = string.Empty,
            },
        ]);

        using var errorHandler = new StaticResponseHttpMessageHandler(
            HttpStatusCode.InternalServerError,
            responseBody,
            "application/problem+json"
        );
        await using var appA = await _StartForwardingNodeAsync(
            time,
            logA,
            schedulerA,
            membershipA,
            discovery: peerDiscovery,
            peerHandler: errorHandler,
            AbortToken
        );

        using var clientA = JobsDashboardHttpHost.Client(appA);
        var cookieA = await JobsDashboardHttpHost.SignInAsync(clientA, "ops", AbortToken);

        using var stopPeer = await JobsDashboardHttpHost.PostAsync(
            clientA,
            $"{JobsDashboardHttpHost.Commands}/jobs.stop-scheduler",
            new
            {
                ids = new[] { idB.ToString() },
                reason = "stop peer returning 500",
                confirmed = true,
            },
            cookieA,
            AbortToken
        );
        stopPeer.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await JobsDashboardHttpHost.ReadAsync(stopPeer, AbortToken);
        var row = body.GetProperty("rows").EnumerateArray().Single();
        row.GetProperty("outcome").GetString().Should().Be("failed");
        row.GetProperty("reason").GetString().Should().Be(expectedReason);
        logA.Entries.Should().ContainSingle(e => e.CommandId == "jobs.stop-scheduler");
    }

    private static async Task<IReadOnlyList<JsonElement>> _GetNodesAsync(
        HttpClient client,
        string cookie,
        CancellationToken cancellationToken
    )
    {
        using var response = await JobsDashboardHttpHost.GetAsync(
            client,
            $"{JobsDashboardHttpHost.Api}/nodes",
            cookie,
            cancellationToken
        );
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await JobsDashboardHttpHost.ReadAsync(response, cancellationToken);

        return [.. body.GetProperty("items").EnumerateArray()];
    }

    private static Task<WebApplication> _StartForwardingNodeAsync(
        FakeTimeProvider time,
        RecordingOperatorLog log,
        IJobsHostScheduler scheduler,
        INodeMembership membership,
        INodeDiscoveryProvider discovery,
        HttpMessageHandler? peerHandler,
        CancellationToken cancellationToken
    )
    {
        return JobsDashboardHttpHost.StartAsync(
            time,
            log,
            cancellationToken,
            configure: services =>
            {
                services.Replace(ServiceDescriptor.Singleton(scheduler));
                services.Replace(ServiceDescriptor.Singleton(membership));
                services.AddSingleton(discovery);

                if (peerHandler is not null)
                {
                    services
                        .AddHttpClient("Headless.Dashboard.Forwarding")
                        .ConfigurePrimaryHttpMessageHandler(() => peerHandler);
                }
            },
            configureDashboard: dashboard =>
                dashboard.ConfigureForwarding(forwarding =>
                {
                    forwarding.Key = _ForwardingSecret;
                    forwarding.ForwardedAccess = DashboardForwardedAccess.Operate;

                    // The wait is real time: a loaded machine can take longer than the product's 3 seconds to serve an
                    // in-process peer, which reads as a peer that did not answer. No test here waits for it to run out.
                    forwarding.ReadTimeout = TimeSpan.FromSeconds(20);
                })
        );
    }

    private sealed class FakeHostScheduler(bool isRunning) : IJobsHostScheduler
    {
        public bool IsRunning { get; private set; } = isRunning;

        public int StartCount { get; private set; }

        public int StopCount { get; private set; }

        public Task StartAsync(CancellationToken cancellationToken = default)
        {
            IsRunning = true;
            StartCount++;

            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken = default)
        {
            IsRunning = false;
            StopCount++;

            return Task.CompletedTask;
        }

        public void RestartIfNeeded(DateTimeOffset? dueAtStore) { }

        public void Restart() { }
    }

    [Theory]
    [InlineData("worker@eu-west@1", "worker@eu-west")]
    [InlineData("worker@eu-west", "worker@eu-west")]
    [InlineData("node-a@3", "node-a")]
    [InlineData("node-a", "node-a")]
    public void node_id_of_preserves_at_signs_in_the_node_id_and_strips_only_the_incarnation_suffix(
        string identity,
        string expectedNodeId
    )
    {
        JobsForwarding.NodeIdOf(identity).Should().Be(expectedNodeId);
    }

    private static INodeMembership _CreateMembership(NodeIdentity local, IReadOnlyList<NodeIdentity> nodes)
    {
        var membership = Substitute.For<INodeMembership>();
        membership.Identity.Returns(local);
        membership.ClusterName.Returns("test-cluster");
        var snapshots = nodes
            .Select(id => new NodeLivenessSnapshot(
                id,
                NodeLivenessState.Alive,
                Role: "worker",
                Metadata: new Dictionary<string, string>(StringComparer.Ordinal),
                LastHeartbeatAt: new DateTimeOffset(2026, 11, 5, 9, 59, 55, TimeSpan.Zero)
            ))
            .ToArray();
        membership
            .GetLivenessSnapshotAsync(Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult<IReadOnlyList<NodeLivenessSnapshot>>(snapshots));

        return membership;
    }

    private sealed class StaticDiscoveryProvider(IList<DashboardNode> nodes) : INodeDiscoveryProvider
    {
        public Task<IList<DashboardNode>> GetNodesAsync(
            string? ns = null,
            CancellationToken cancellationToken = default
        ) => Task.FromResult(nodes);

        public Task<DashboardNode?> GetNodeAsync(
            string nodeName,
            string? ns = null,
            CancellationToken cancellationToken = default
        ) => Task.FromResult(nodes.FirstOrDefault(n => string.Equals(n.Name, nodeName, StringComparison.Ordinal)));
    }

    private sealed class FailingHttpMessageHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        ) => throw new HttpRequestException("Peer unreachable");
    }

    private sealed class StaticResponseHttpMessageHandler(HttpStatusCode statusCode, string body, string mediaType)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        ) =>
            Task.FromResult(
                new HttpResponseMessage(statusCode)
                {
                    Content = new StringContent(body, System.Text.Encoding.UTF8, mediaType),
                }
            );
    }
}
