// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using Headless.Dashboard;
using Headless.Messaging;
using Headless.Messaging.Dashboard;
using Headless.Messaging.Persistence;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Tests.Module;

namespace Tests.Forwarding;

/// <summary>
/// A command on another node's row, sent from node A to node B: who B admits, at what access, and what B records.
/// </summary>
public sealed class ForwardingCommandTests : TestBase
{
    private const string _Commands = MessagingCommandHost.Commands;

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 11, 8, 12, 0, 0, TimeSpan.Zero));
    private readonly PeerNetwork _network = new();
    private readonly StaticDiscovery _discoveryA = new();
    private readonly StaticDiscovery _discoveryB = new();
    private readonly RecordingOperatorLog _logA = new();
    private readonly RecordingOperatorLog _logB = new();

    public ForwardingCommandTests()
    {
        _discoveryA.Set(ForwardingHost.Entry("node-b", "https://node-b"));
    }

    [Fact]
    public async Task should_run_on_node_b_and_record_the_operator_via_node_a_when_node_a_forwards_a_re_execute()
    {
        // given
        await using var nodeB = await _StartBAsync(_Operate);
        await using var nodeA = await _StartAAsync();
        var storageB = nodeB.Services.GetRequiredService<IDataStorage>();
        var row = await MessagingCommandHost.InboxFailureAsync(storageB, "order-1", AbortToken);
        using var client = MessagingCommandHost.Client(nodeA);
        var cookie = await MessagingCommandHost.SignInAsync(client, "ops", AbortToken);

        // when
        using var response = await _ReExecuteAsync(client, cookie, _IdOnB(row));

        // then
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = (await MessagingCommandHost.ReadAsync(response, AbortToken)).GetProperty("rows")[0];
        result.GetProperty("id").GetString().Should().Be(_IdOnB(row));
        result.GetProperty("outcome").GetString().Should().Be("done");

        _logB
            .Entries.Should()
            .ContainSingle()
            .Which.Should()
            .Match<OperatorLogEntry>(entry =>
                entry.Action == OperatorLogAction.Run
                && entry.CommandId == MessagingCommands.ReExecuteId
                && entry.Actor == "ops via node-a"
                && entry.Done == 1
            );
        (await _ReceivedCountAsync(storageB)).Should().Be(2);

        var call = _network.Calls.Should().ContainSingle(sent => sent.Method == HttpMethod.Post).Subject;
        call.Caller.Should().Be("node-a");
        call.Uri.Should().Be(new Uri($"https://node-b{_Commands}/{MessagingCommands.ReExecuteId}"));
        call.Signed.Should().BeTrue();
        call.CarriedRawKey.Should().BeFalse();
        call.Access.Should().Be(ForwardingProtocol.AccessOperate);
        call.Actor.Should().Be("ops");
    }

    [Theory]
    [InlineData(MessagingCommands.PurgeId, false)]
    [InlineData(MessagingCommands.PurgeId, true)]
    [InlineData(MessagingCommands.DeleteId, false)]
    [InlineData(MessagingCommands.DeleteId, true)]
    public async Task should_publish_the_row_as_gone_on_both_nodes_when_node_a_forwards_a_purge_or_delete(
        string commandId,
        bool asOperation
    )
    {
        // given: node B's change feed never carries a removed row, so node A's views depend on node A's own word
        var publishedA = new RecordingEventPublisher();
        var publishedB = new RecordingEventPublisher();
        await using var nodeB = await _StartBAsync(_Operate, services =>
            services.AddSingleton<IDashboardEventPublisher>(publishedB)
        );
        await using var nodeA = await _StartAAsync(configure: services =>
            services.AddSingleton<IDashboardEventPublisher>(publishedA)
        );
        var storageB = nodeB.Services.GetRequiredService<IDataStorage>();
        var isPurge = string.Equals(commandId, MessagingCommands.PurgeId, StringComparison.Ordinal);
        var row = isPurge
            ? await MessagingCommandHost.InboxFailureAsync(storageB, "order-1", AbortToken)
            : await MessagingRows.PublishedAsync(storageB, "order-1", StatusName.Failed, AbortToken);
        using var client = MessagingCommandHost.Client(nodeA);
        var cookie = await MessagingCommandHost.SignInAsync(client, "ops", AbortToken);

        // when
        using var response = asOperation
            ? await MessagingCommandHost.RunOperationAsync(
                client,
                commandId,
                new { node = "node-b", status = "Failed" },
                typedCount: 1,
                cookie,
                AbortToken
            )
            : await MessagingCommandHost.PostAsync(
                client,
                $"{_Commands}/{commandId}",
                new
                {
                    ids = new[] { _IdOnB(row) },
                    reason = "poison message",
                    confirmed = true,
                },
                cookie,
                AbortToken
            );

        // then
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var kind = isPurge ? MessagingViews.ReceivedKind : MessagingViews.PublishedKind;
        _Gone(publishedA).Should().Equal((kind, _IdOnB(row), "node-b"));
        _Gone(publishedB).Should().Equal((kind, _IdOnB(row), null));
    }

    [Fact]
    public async Task should_publish_the_row_as_gone_on_both_nodes_when_node_a_forwards_a_revoke()
    {
        // given
        var publishedA = new RecordingEventPublisher();
        var publishedB = new RecordingEventPublisher();
        await using var nodeB = await _StartBAsync(_Operate, services =>
            services.AddSingleton<IDashboardEventPublisher>(publishedB)
        );
        await using var nodeA = await _StartAAsync(configure: services =>
            services.AddSingleton<IDashboardEventPublisher>(publishedA)
        );
        var storageB = nodeB.Services.GetRequiredService<IDataStorage>();
        var scheduled = await storageB.StoreScheduledMessageAsync(
            MessagingRows.Name,
            MessagingRows.Medium("invoice-fwd-revoke"),
            _time.GetUtcNow().AddHours(1),
            cancellationToken: AbortToken
        );
        var id = $"node-b~primary~{scheduled.StorageId:D}";
        using var client = MessagingCommandHost.Client(nodeA);
        var cookie = await MessagingCommandHost.SignInAsync(client, "ops", AbortToken);

        // when
        using var response = await MessagingCommandHost.PostAsync(
            client,
            $"{_Commands}/{MessagingCommands.RevokeId}",
            new { ids = new[] { id }, confirmed = true },
            cookie,
            AbortToken
        );

        // then
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        _Gone(publishedA).Should().Equal((MessagingViews.PublishedKind, id, "node-b"));
        _Gone(publishedB).Should().Equal((MessagingViews.PublishedKind, id, null));
    }

    [Fact]
    public async Task should_publish_nothing_as_gone_when_node_b_refuses_the_forwarded_purge()
    {
        // given: node B caps forwarded calls at view
        var publishedA = new RecordingEventPublisher();
        await using var nodeB = await _StartBAsync();
        await using var nodeA = await _StartAAsync(configure: services =>
            services.AddSingleton<IDashboardEventPublisher>(publishedA)
        );
        var storageB = nodeB.Services.GetRequiredService<IDataStorage>();
        var row = await MessagingCommandHost.InboxFailureAsync(storageB, "order-1", AbortToken);
        using var client = MessagingCommandHost.Client(nodeA);
        var cookie = await MessagingCommandHost.SignInAsync(client, "ops", AbortToken);

        // when
        using var response = await MessagingCommandHost.PostAsync(
            client,
            $"{_Commands}/{MessagingCommands.PurgeId}",
            new
            {
                ids = new[] { _IdOnB(row) },
                reason = "poison message",
                confirmed = true,
            },
            cookie,
            AbortToken
        );

        // then
        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        _Gone(publishedA).Should().BeEmpty();
        (await _ReceivedCountAsync(storageB)).Should().Be(1);
    }

    [Fact]
    public async Task should_refuse_with_401_and_touch_no_row_when_the_forwarding_key_is_wrong_or_missing()
    {
        // given
        await using var nodeB = await _StartBAsync(options =>
        {
            options.Key = new string('x', DashboardForwardingOptions.MinimumKeyLength);
            options.ForwardedAccess = DashboardForwardedAccess.Operate;
        });
        await using var nodeA = await _StartAAsync();
        var storageB = nodeB.Services.GetRequiredService<IDataStorage>();
        var row = await MessagingCommandHost.InboxFailureAsync(storageB, "order-1", AbortToken);
        using var client = MessagingCommandHost.Client(nodeA);
        using var clientB = MessagingCommandHost.Client(nodeB);
        var cookie = await MessagingCommandHost.SignInAsync(client, "ops", AbortToken);

        // when
        using var forwarded = await _ReExecuteAsync(client, cookie, _IdOnB(row));
        using var wrongKey = await _SendAsPeerAsync(clientB, _ReExecuteBody(_IdOnB(row)), ForwardingHost.Key);
        using var noKey = await _SendAsPeerAsync(clientB, _ReExecuteBody(_IdOnB(row)), key: null);

        // then
        forwarded.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await _DetailAsync(forwarded)).Should().Be("Node node-b rejected this node's forwarding key");
        nodeA.Services.GetRequiredService<PeerDirectory>().StatusOf("node-b")!.State.Should().Be(PeerState.KeyRejected);

        foreach (var refused in new[] { wrongKey, noKey })
        {
            refused.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
            _Refusal(refused).Should().Be(ForwardingProtocol.RefusalKey);
            (await refused.Content.ReadAsStringAsync(AbortToken)).Should().NotContain(ForwardingHost.Key);
        }

        _logB.Entries.Should().BeEmpty();
        (await _ReceivedCountAsync(storageB)).Should().Be(1);
    }

    [Fact]
    public async Task should_refuse_with_403_policy_denied_and_touch_no_row_when_the_host_policy_denies_the_node()
    {
        // given
        await using var nodeB = await _StartBAsync(_PolicyMode, PeerIdentityHandler.AddTo);
        await using var nodeA = await _StartAAsync(_PolicyMode, services => _PresentIdentity(services, "rogue"));
        var storageB = nodeB.Services.GetRequiredService<IDataStorage>();
        var row = await MessagingCommandHost.InboxFailureAsync(storageB, "order-1", AbortToken);
        using var client = MessagingCommandHost.Client(nodeA);
        var cookie = await MessagingCommandHost.SignInAsync(client, "ops", AbortToken);

        // when
        using var forwarded = await _ReExecuteAsync(client, cookie, _IdOnB(row));

        // then
        forwarded.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await _DetailAsync(forwarded)).Should().Be("Node node-b denied this node by its forwarding policy");
        nodeA
            .Services.GetRequiredService<PeerDirectory>()
            .StatusOf("node-b")!
            .State.Should()
            .Be(PeerState.PolicyDenied);
        _logB.Entries.Should().BeEmpty();
        (await _ReceivedCountAsync(storageB)).Should().Be(1);
    }

    [Fact]
    public async Task should_admit_the_node_by_the_host_policy_and_send_no_key_when_a_policy_replaces_the_key()
    {
        // given
        await using var nodeB = await _StartBAsync(_PolicyMode, PeerIdentityHandler.AddTo);
        await using var nodeA = await _StartAAsync(_PolicyMode, services => _PresentIdentity(services, "node-a"));
        var storageB = nodeB.Services.GetRequiredService<IDataStorage>();
        var row = await MessagingCommandHost.InboxFailureAsync(storageB, "order-1", AbortToken);
        using var client = MessagingCommandHost.Client(nodeA);
        var cookie = await MessagingCommandHost.SignInAsync(client, "ops", AbortToken);

        // when
        using var forwarded = await _ReExecuteAsync(client, cookie, _IdOnB(row));

        // then
        forwarded.StatusCode.Should().Be(HttpStatusCode.OK);
        _logB.Entries.Should().ContainSingle().Which.Actor.Should().Be("ops via node-a");
        _network.Calls.Should().NotBeEmpty().And.OnlyContain(sent => !sent.Signed && !sent.CarriedRawKey);
    }

    [Fact]
    public async Task should_refuse_with_403_access_denied_when_a_forwarded_write_asserts_view()
    {
        // given
        await using var nodeB = await _StartBAsync(_Operate);
        var storageB = nodeB.Services.GetRequiredService<IDataStorage>();
        var row = await MessagingCommandHost.InboxFailureAsync(storageB, "order-1", AbortToken);
        using var clientB = MessagingCommandHost.Client(nodeB);

        // when
        using var response = await _SendAsPeerAsync(
            clientB,
            _ReExecuteBody(_IdOnB(row)),
            ForwardingHost.Key,
            access: ForwardingProtocol.AccessView
        );

        // then
        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        _Refusal(response).Should().Be(ForwardingProtocol.RefusalAccess);
        _logB.Entries.Should().BeEmpty();
        (await _ReceivedCountAsync(storageB)).Should().Be(1);
    }

    [Fact]
    public async Task should_name_the_view_only_ceiling_when_node_b_caps_forwarded_calls_at_view()
    {
        // given: node B keeps the default ceiling
        await using var nodeB = await _StartBAsync();
        await using var nodeA = await _StartAAsync();
        var storageB = nodeB.Services.GetRequiredService<IDataStorage>();
        var row = await MessagingCommandHost.InboxFailureAsync(storageB, "order-1", AbortToken);
        var id = _IdOnB(row);
        using var client = MessagingCommandHost.Client(nodeA);
        var cookie = await MessagingCommandHost.SignInAsync(client, "ops", AbortToken);

        // when
        using var allowed = await MessagingCommandHost.GetAsync(
            client,
            $"{_Commands}/allowed?kind=received&id={Uri.EscapeDataString(id)}",
            cookie,
            AbortToken
        );
        using var run = await _ReExecuteAsync(client, cookie, id);

        // then
        allowed.StatusCode.Should().Be(HttpStatusCode.OK);
        var reExecute = (await MessagingCommandHost.ReadAsync(allowed, AbortToken))
            .GetProperty("objects")[0]
            .GetProperty("commands")
            .EnumerateArray()
            .Single(command =>
                string.Equals(
                    command.GetProperty("id").GetString(),
                    MessagingCommands.ReExecuteId,
                    StringComparison.Ordinal
                )
            );
        reExecute.GetProperty("allowed").GetBoolean().Should().BeFalse();
        reExecute
            .GetProperty("disabledReason")
            .GetString()
            .Should()
            .Be("Node node-b accepts view-only forwarded calls");

        run.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await _DetailAsync(run)).Should().Be("Node node-b accepts view-only forwarded calls");
        _logB.Entries.Should().BeEmpty();
        (await _ReceivedCountAsync(storageB)).Should().Be(1);
    }

    [Fact]
    public async Task should_show_peer_status_or_detail_when_peer_allowed_answers_500_or_400()
    {
        // given: node B answers 500 with no detail, then 400 with a problem detail, to /peer/allowed
        var status = HttpStatusCode.InternalServerError;
        var body = string.Empty;
        _network.Answer("node-b", request =>
            request.RequestUri!.AbsolutePath.EndsWith("/peer/allowed", StringComparison.Ordinal)
                ? new HttpResponseMessage(status)
                {
                    Content = new StringContent(body, System.Text.Encoding.UTF8, "application/problem+json"),
                }
                : null
        );
        await using var nodeA = await _StartAAsync();
        var id = $"node-b~primary~{Guid.NewGuid():D}";
        using var client = MessagingCommandHost.Client(nodeA);
        var cookie = await MessagingCommandHost.SignInAsync(client, "ops", AbortToken);

        // when
        using var on500 = await MessagingCommandHost.GetAsync(
            client,
            $"{_Commands}/allowed?kind=received&id={Uri.EscapeDataString(id)}",
            cookie,
            AbortToken
        );
        status = HttpStatusCode.BadRequest;
        body = """{"detail":"Bad request from peer"}""";
        using var on400 = await MessagingCommandHost.GetAsync(
            client,
            $"{_Commands}/allowed?kind=received&id={Uri.EscapeDataString(id)}",
            cookie,
            AbortToken
        );

        // then
        on500.StatusCode.Should().Be(HttpStatusCode.OK);
        var cmd500 = (await MessagingCommandHost.ReadAsync(on500, AbortToken))
            .GetProperty("objects")[0]
            .GetProperty("commands")
            .EnumerateArray()
            .First();
        cmd500.GetProperty("allowed").GetBoolean().Should().BeFalse();
        cmd500.GetProperty("disabledReason").GetString().Should().Be("Node node-b answered 500");

        on400.StatusCode.Should().Be(HttpStatusCode.OK);
        var cmd400 = (await MessagingCommandHost.ReadAsync(on400, AbortToken))
            .GetProperty("objects")[0]
            .GetProperty("commands")
            .EnumerateArray()
            .First();
        cmd400.GetProperty("allowed").GetBoolean().Should().BeFalse();
        cmd400.GetProperty("disabledReason").GetString().Should().Be("Bad request from peer");
    }

    [Theory]
    [InlineData(false, null)]
    [InlineData(true, """{"detail":"Database failed after write."}""")]
    [InlineData(true, "")]
    public async Task should_report_failed_row_and_log_operator_entry_when_peer_command_reply_is_lost_or_500(
        bool answer500,
        string? body
    )
    {
        // given: node B either does not answer at all (lost reply) or answers 500 (with or without a detail)
        if (answer500)
        {
            _network.Answer("node-b", _ => new HttpResponseMessage(HttpStatusCode.InternalServerError)
            {
                Content = new StringContent(
                    body ?? string.Empty,
                    System.Text.Encoding.UTF8,
                    "application/problem+json"
                ),
            });
        }

        await using var nodeA = await _StartAAsync();
        var id = $"node-b~primary~{Guid.NewGuid():D}";
        using var client = MessagingCommandHost.Client(nodeA);
        var cookie = await MessagingCommandHost.SignInAsync(client, "ops", AbortToken);

        // when
        using var response = await _ReExecuteAsync(client, cookie, id);

        // then: 200 with a failed row and an operator log entry, because the peer may have applied the change
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var row = (await MessagingCommandHost.ReadAsync(response, AbortToken))
            .GetProperty("rows")
            .EnumerateArray()
            .Should()
            .ContainSingle()
            .Subject;
        row.GetProperty("id").GetString().Should().Be(id);
        row.GetProperty("outcome").GetString().Should().Be("failed");

        if (answer500 && string.IsNullOrEmpty(body))
        {
            row.GetProperty("reason").GetString().Should().Be("Node node-b failed to run the command (500).");
        }
        else
        {
            row.GetProperty("reason").GetString().Should().NotBeNullOrWhiteSpace();
        }

        _logA.Entries.Should().ContainSingle(entry => entry.CommandId == MessagingCommands.ReExecuteId);
    }

    [Theory]
    [InlineData("<html><body>Proxy page</body></html>", "text/html")]
    [InlineData("{}", "application/json")]
    [InlineData("{\"rows\":null}", "application/json")]
    [InlineData("{\"rows\":[]}", "application/json")]
    [InlineData("{\"rows\":[null]}", "application/json")]
    [InlineData("{\"rows\":[{\"id\":null,\"outcome\":\"done\"}]}", "application/json")]
    [InlineData("{\"rows\":[{\"id\":\"\",\"outcome\":\"done\"}]}", "application/json")]
    public async Task should_report_failed_row_and_log_operator_entry_when_peer_answers_200_with_unreadable_body(
        string responseBody,
        string mediaType
    )
    {
        // given: node B answers 200 OK with a body that cannot be parsed as command rows
        _network.Answer("node-b", _ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(responseBody, System.Text.Encoding.UTF8, mediaType),
        });
        await using var nodeA = await _StartAAsync();
        var id = $"node-b~primary~{Guid.NewGuid():D}";
        using var client = MessagingCommandHost.Client(nodeA);
        var cookie = await MessagingCommandHost.SignInAsync(client, "ops", AbortToken);

        // when
        using var response = await _ReExecuteAsync(client, cookie, id);

        // then
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var row = (await MessagingCommandHost.ReadAsync(response, AbortToken))
            .GetProperty("rows")
            .EnumerateArray()
            .Should()
            .ContainSingle()
            .Subject;
        row.GetProperty("outcome").GetString().Should().Be("failed");
        row.GetProperty("reason")
            .GetString()
            .Should()
            .Contain("node-b")
            .And.Contain("took the command, but its answer cannot be read");
        _logA.Entries.Should().ContainSingle(entry => entry.CommandId == MessagingCommands.ReExecuteId);
    }

    [Fact]
    public async Task should_judge_a_signed_in_viewer_by_the_session_when_it_forges_the_forwarding_headers()
    {
        // given
        await using var nodeB = await _StartBAsync(_Operate);
        var storageB = nodeB.Services.GetRequiredService<IDataStorage>();
        var row = await MessagingCommandHost.InboxFailureAsync(storageB, "order-1", AbortToken);
        using var clientB = MessagingCommandHost.Client(nodeB);
        var viewer = await MessagingCommandHost.SignInAsync(clientB, "viewer", AbortToken);

        // when: the viewer's browser sends the hop, operator, and operate headers without the key
        using var write = await _SendAsPeerAsync(clientB, _ReExecuteBody(_IdOnB(row)), key: null, cookie: viewer);
        using var peerSurface = await MessagingCommandHost.GetAsync(
            clientB,
            "/headless/api/messaging/peer/attention",
            viewer,
            AbortToken
        );
        using var peerTrace = await MessagingCommandHost.PostAsync(
            clientB,
            "/headless/api/messaging/peer/trace",
            new { correlationId = "order-1", limit = 10 },
            viewer,
            AbortToken
        );
        using var peerResolve = await MessagingCommandHost.PostAsync(
            clientB,
            "/headless/api/messaging/peer/resolve",
            new { query = "order-1" },
            viewer,
            AbortToken
        );

        // then
        write.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        peerSurface.StatusCode.Should().Be(HttpStatusCode.NotFound);
        peerTrace.StatusCode.Should().Be(HttpStatusCode.NotFound);
        peerResolve.StatusCode.Should().Be(HttpStatusCode.NotFound);
        _logB.Entries.Should().BeEmpty();
        (await _ReceivedCountAsync(storageB)).Should().Be(1);
    }

    [Fact]
    public async Task should_send_nothing_and_name_an_insecure_peer_when_discovery_lists_an_http_address()
    {
        // given
        _discoveryA.Set(ForwardingHost.Entry("node-b", "http://node-b"));
        await using var nodeB = await _StartBAsync(_Operate);
        await using var nodeA = await _StartAAsync();
        var storageB = nodeB.Services.GetRequiredService<IDataStorage>();
        var row = await MessagingCommandHost.InboxFailureAsync(storageB, "order-1", AbortToken);
        using var client = MessagingCommandHost.Client(nodeA);
        var cookie = await MessagingCommandHost.SignInAsync(client, "ops", AbortToken);

        // when
        using var run = await _ReExecuteAsync(client, cookie, _IdOnB(row));

        // then
        run.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await _DetailAsync(run)).Should().Contain("insecure peer");
        _network.Calls.Should().BeEmpty();
        nodeA
            .Services.GetRequiredService<PeerDirectory>()
            .StatusOf("node-b")!
            .State.Should()
            .Be(PeerState.InsecurePeer);
        _logB.Entries.Should().BeEmpty();
    }

    [Fact]
    public async Task should_call_an_http_peer_when_insecure_peers_are_allowed()
    {
        // given
        _discoveryA.Set(ForwardingHost.Entry("node-b", "http://node-b"));
        await using var nodeB = await _StartBAsync(_Operate);
        await using var nodeA = await _StartAAsync(options => options.AllowInsecurePeers = true);
        var storageB = nodeB.Services.GetRequiredService<IDataStorage>();
        var row = await MessagingCommandHost.InboxFailureAsync(storageB, "order-1", AbortToken);
        using var client = MessagingCommandHost.Client(nodeA);
        var cookie = await MessagingCommandHost.SignInAsync(client, "ops", AbortToken);

        // when
        using var run = await _ReExecuteAsync(client, cookie, _IdOnB(row));

        // then
        run.StatusCode.Should().Be(HttpStatusCode.OK);
        _network.Calls.Should().NotBeEmpty().And.OnlyContain(sent => sent.Uri.Scheme == Uri.UriSchemeHttp);
        _logB.Entries.Should().ContainSingle().Which.Actor.Should().Be("ops via node-a");
    }

    [Fact]
    public async Task should_run_on_this_node_and_call_no_peer_when_discovery_lists_this_node_itself()
    {
        // given
        _discoveryA.Set(ForwardingHost.Entry("node-a", "https://node-a"));
        await using var nodeA = await _StartAAsync(_Operate);
        _network.Add("node-a", nodeA);
        var storageA = nodeA.Services.GetRequiredService<IDataStorage>();
        var row = await MessagingCommandHost.InboxFailureAsync(storageA, "order-1", AbortToken);
        using var client = MessagingCommandHost.Client(nodeA);
        var cookie = await MessagingCommandHost.SignInAsync(client, "ops", AbortToken);

        // when
        using var run = await _ReExecuteAsync(client, cookie, $"node-a~primary~{row.StorageId:D}");

        // then
        run.StatusCode.Should().Be(HttpStatusCode.OK);
        _network.Calls.Should().BeEmpty();
        _logA.Entries.Should().ContainSingle().Which.Actor.Should().Be("ops");
    }

    [Theory]
    [InlineData("GET", "/peer/changes", null, "cursor", "required")]
    [InlineData("POST", "/peer/trace", null, "correlationId", "required")]
    [InlineData("POST", "/peer/trace", """{"limit":10}""", "correlationId", "required")]
    [InlineData(
        "POST",
        "/peer/trace",
        "{\"correlationId\":\"" + _TooLongId + "\",\"limit\":10}",
        "correlationId",
        "maxLength"
    )]
    [InlineData("POST", "/peer/trace", """{"correlationId":"order-1"}""", "limit", "invalid")]
    [InlineData("POST", "/peer/trace", """{"correlationId":"order-1","limit":0}""", "limit", "invalid")]
    [InlineData("POST", "/peer/trace", """{"correlationId":"order-1","limit":10001}""", "limit", "invalid")]
    [InlineData("GET", "/peer/payload?kind=received", null, "id", "required")]
    [InlineData("GET", "/peer/allowed?id=node-b~primary~x", null, "kind", "required")]
    [InlineData("POST", "/peer/operations/messaging.re-execute/scope", "not json", "body", "json")]
    [InlineData(
        "POST",
        "/peer/operations/messaging.re-execute/chunk",
        """{"token":"not-a-token","reason":"incident 42"}""",
        "token",
        "invalid"
    )]
    public async Task should_answer_a_validation_problem_naming_the_field_when_a_peer_call_lacks_valid_input(
        string method,
        string path,
        string? body,
        string field,
        string rule
    )
    {
        // given
        await using var nodeB = await _StartBAsync(_Operate);
        using var clientB = MessagingCommandHost.Client(nodeB);
        using var request = new HttpRequestMessage(
            new HttpMethod(method),
            new Uri("/headless/api/messaging" + path, UriKind.Relative)
        );
        request.Headers.TryAddWithoutValidation(ForwardingProtocol.HopHeader, "node-a");
        request.Headers.TryAddWithoutValidation(ForwardingProtocol.ActorHeader, "ops");
        request.Headers.TryAddWithoutValidation(ForwardingProtocol.AccessHeader, ForwardingProtocol.AccessOperate);
        request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");

        if (body is not null)
        {
            request.Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json");
        }

        await ForwardingHost.SignAsync(request, _time, AbortToken);

        // when
        using var response = await clientB.SendAsync(request, AbortToken);

        // then: the calling node shows the detail, so it stays the refusal's message
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var problem = await MessagingCommandHost.ReadAsync(response, AbortToken);
        problem.GetProperty("errors").GetProperty(field).GetArrayLength().Should().BePositive();
        problem.GetProperty("rules").GetProperty(field).GetString().Should().Be(rule);
        problem.GetProperty("detail").GetString().Should().NotBeNullOrWhiteSpace();
        _logB.Entries.Should().BeEmpty();
    }

    private const string _FiftyChars = "01234567890123456789012345678901234567890123456789";

    // One character past the longest correlation id a store holds.
    private const string _TooLongId = _FiftyChars + _FiftyChars + _FiftyChars + _FiftyChars + "x";

    private static void _Operate(DashboardForwardingOptions options) =>
        options.ForwardedAccess = DashboardForwardedAccess.Operate;

    private static void _PolicyMode(DashboardForwardingOptions options)
    {
        options.Key = null;
        options.Policy = PeerIdentityHandler.PolicyName;
        options.ForwardedAccess = DashboardForwardedAccess.Operate;
    }

    private static void _PresentIdentity(IServiceCollection services, string name)
    {
        PeerIdentityHandler.AddTo(services);
        services.AddHttpClient(ForwardingProtocol.ClientName).AddHttpMessageHandler(() => new PeerIdentityHeader(name));
    }

    private async Task<WebApplication> _StartBAsync(
        Action<DashboardForwardingOptions>? options = null,
        Action<IServiceCollection>? configure = null
    )
    {
        var app = await ForwardingHost.StartAsync(
            "node-b",
            _network,
            _discoveryB,
            _time,
            _logB,
            AbortToken,
            options,
            configure
        );
        _network.Add("node-b", app);

        return app;
    }

    private Task<WebApplication> _StartAAsync(
        Action<DashboardForwardingOptions>? options = null,
        Action<IServiceCollection>? configure = null
    ) => ForwardingHost.StartAsync("node-a", _network, _discoveryA, _time, _logA, AbortToken, options, configure);

    private static IEnumerable<(string Kind, string Id, string? Node)> _Gone(RecordingEventPublisher published) =>
        published
            .Events.Where(static e => e.Change is { Projection: null })
            .Select(static e => (e.Change!.Target.Kind, e.Change.Target.Id, e.Change.Target.Node));

    private static string _IdOnB(MediumMessage row) => $"node-b~primary~{row.StorageId:D}";

    private static object _ReExecuteBody(string id) => new { ids = new[] { id }, confirmed = true };

    private Task<HttpResponseMessage> _ReExecuteAsync(HttpClient client, string cookie, string id) =>
        MessagingCommandHost.PostAsync(
            client,
            $"{_Commands}/{MessagingCommands.ReExecuteId}",
            _ReExecuteBody(id),
            cookie,
            AbortToken
        );

    /// <summary>
    /// Sends a re-execute straight to a node as node A would forward it, signed with <paramref name="key"/>, or unsigned
    /// when it is <see langword="null"/>.
    /// </summary>
    private async Task<HttpResponseMessage> _SendAsPeerAsync(
        HttpClient client,
        object body,
        string? key,
        string access = ForwardingProtocol.AccessOperate,
        string? cookie = null
    )
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            new Uri($"{_Commands}/{MessagingCommands.ReExecuteId}", UriKind.Relative)
        )
        {
            Content = System.Net.Http.Json.JsonContent.Create(body),
        };
        request.Headers.TryAddWithoutValidation(ForwardingProtocol.HopHeader, "node-a");
        request.Headers.TryAddWithoutValidation(ForwardingProtocol.ActorHeader, "ops");
        request.Headers.TryAddWithoutValidation(ForwardingProtocol.AccessHeader, access);
        request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
        request.Headers.TryAddWithoutValidation("X-Headless-Dashboard-Channel", "ui");

        if (key is not null)
        {
            await ForwardingHost.SignAsync(request, _time, AbortToken, key);
        }

        if (cookie is not null)
        {
            request.Headers.TryAddWithoutValidation("Cookie", cookie);
        }

        return await client.SendAsync(request, AbortToken);
    }

    private async Task<string?> _DetailAsync(HttpResponseMessage response) =>
        (await MessagingCommandHost.ReadAsync(response, AbortToken)).GetProperty("detail").GetString();

    private static string? _Refusal(HttpResponseMessage response) =>
        response.Headers.TryGetValues(ForwardingProtocol.RefusalHeader, out var values) ? values.First() : null;

    private async Task<long> _ReceivedCountAsync(IDataStorage storage) =>
        (
            await storage
                .GetMonitoringApi()
                .CountMessagesAsync(new MessageListQuery { MessageType = MessageType.Subscribe }, 10, AbortToken)
        ).Count;
}
