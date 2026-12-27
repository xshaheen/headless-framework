// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using System.Net;
using Headless.Dashboard;
using Headless.Messaging;
using Headless.Messaging.Dashboard;
using Headless.Messaging.Persistence;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Tests.Module;

namespace Tests.Forwarding;

/// <summary>
/// Which node answers a read, a Needs you, or an Operation that names another node, and what the serving node shows
/// when that node cannot answer.
/// </summary>
public sealed class ForwardingNodeTests : TestBase
{
    private const string _Api = "/headless/api/messaging";
    private const string _Commands = MessagingCommandHost.Commands;

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 11, 8, 12, 0, 0, TimeSpan.Zero));
    private readonly PeerNetwork _network = new();
    private readonly StaticDiscovery _discoveryA = new();
    private readonly StaticDiscovery _discoveryB = new();
    private readonly RecordingOperatorLog _logA = new();
    private readonly RecordingOperatorLog _logB = new();

    public ForwardingNodeTests()
    {
        _discoveryA.Set(ForwardingHost.Entry("node-b", "https://node-b"));
    }

    [Fact]
    public async Task should_refuse_with_404_and_call_no_node_when_the_node_parameter_names_no_discovered_node()
    {
        // given
        await using var nodeA = await _StartAAsync();
        using var client = MessagingCommandHost.Client(nodeA);
        var cookie = await MessagingCommandHost.SignInAsync(client, "ops", AbortToken);

        // when
        using var response = await MessagingCommandHost.GetAsync(
            client,
            $"{_Api}/received?node=node-x",
            cookie,
            AbortToken
        );

        // then
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await _DetailAsync(response)).Should().Be("Discovery lists no Messaging node named 'node-x'.");
        _network.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task should_relay_the_read_to_node_b_and_show_its_rows_when_the_node_parameter_names_node_b()
    {
        // given
        await using var nodeB = await _StartBAsync();
        await using var nodeA = await _StartAAsync();
        var row = await MessagingCommandHost.InboxFailureAsync(
            nodeB.Services.GetRequiredService<IDataStorage>(),
            "order-1",
            AbortToken
        );
        using var client = MessagingCommandHost.Client(nodeA);
        var cookie = await MessagingCommandHost.SignInAsync(client, "ops", AbortToken);

        // when
        using var response = await MessagingCommandHost.GetAsync(
            client,
            $"{_Api}/received?node=node-b",
            cookie,
            AbortToken
        );

        // then
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync(AbortToken)).Should().Contain(row.StorageId.ToString("D"));
        var call = _network.Calls.Should().ContainSingle().Subject;
        call.Uri.Should().Be(new Uri("https://node-b/headless/api/messaging/received"));
        call.Access.Should().Be(ForwardingProtocol.AccessView);
        call.Actor.Should().Be("ops");
    }

    [Fact]
    public async Task should_relay_a_viewers_search_to_node_b_as_a_post_with_its_body_and_show_node_b_matches()
    {
        // given: node B holds the row; a viewer, who may not operate, searches from node A
        await using var nodeB = await _StartBAsync();
        await using var nodeA = await _StartAAsync();
        var row = await nodeB
            .Services.GetRequiredService<IDataStorage>()
            .StoreMessageAsync(
                MessagingRows.Name,
                new Message(
                    new Dictionary<string, string?>(StringComparer.Ordinal)
                    {
                        [Headers.MessageId] = "order-991",
                        [Headers.MessageName] = MessagingRows.Name,
                    },
                    new { Order = "ORD-991" }
                ),
                cancellationToken: AbortToken
            );
        using var client = MessagingCommandHost.Client(nodeA);
        var cookie = await MessagingCommandHost.SignInAsync(client, "viewer", AbortToken);

        // when
        using var response = await MessagingCommandHost.PostAsync(
            client,
            $"{_Api}/published/search?node=node-b",
            new { content = "ORD-991" },
            cookie,
            AbortToken
        );

        // then: node B admits the search as a read and answers with its row; the text never sits in a URL
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync(AbortToken)).Should().Contain(row.StorageId.ToString("D"));
        var call = _network.Calls.Should().ContainSingle().Subject;
        call.Method.Should().Be(HttpMethod.Post);
        call.Uri.Should().Be(new Uri("https://node-b/headless/api/messaging/published/search"));
        call.Access.Should().Be(ForwardingProtocol.AccessView);
    }

    [Fact]
    public async Task should_answer_502_with_the_node_state_and_none_of_its_own_rows_when_node_b_does_not_answer()
    {
        // given: discovery lists node B, but nothing answers at its address
        await using var nodeA = await _StartAAsync();
        var local = await MessagingCommandHost.InboxFailureAsync(
            nodeA.Services.GetRequiredService<IDataStorage>(),
            "order-1",
            AbortToken
        );
        using var client = MessagingCommandHost.Client(nodeA);
        var cookie = await MessagingCommandHost.SignInAsync(client, "ops", AbortToken);

        // when
        using var response = await MessagingCommandHost.GetAsync(
            client,
            $"{_Api}/received?node=node-b",
            cookie,
            AbortToken
        );

        // then
        response.StatusCode.Should().Be(HttpStatusCode.BadGateway);
        response.Headers.GetValues(ForwardingProtocol.NodeStateHeader).Should().Equal(PeerState.NotAnswering.ToWire());
        var body = await response.Content.ReadAsStringAsync(AbortToken);
        body.Should().Contain("Node node-b is not answering").And.NotContain(local.StorageId.ToString("D"));
    }

    [Fact]
    public async Task should_serve_a_forwarded_read_here_and_forward_it_no_further_when_it_names_another_node()
    {
        // given: node B's discovery lists node C, and node A's forwarded call names it
        _discoveryB.Set(ForwardingHost.Entry("node-c", "https://node-c"));
        await using var nodeB = await _StartBAsync();
        using var clientB = MessagingCommandHost.Client(nodeB);
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            new Uri($"{_Api}/received?node=node-c", UriKind.Relative)
        );
        request.Headers.TryAddWithoutValidation(ForwardingProtocol.HopHeader, "node-a");
        request.Headers.TryAddWithoutValidation(ForwardingProtocol.ActorHeader, "ops");
        request.Headers.TryAddWithoutValidation(ForwardingProtocol.AccessHeader, ForwardingProtocol.AccessView);
        await ForwardingHost.SignAsync(request, _time, AbortToken);

        // when
        using var response = await clientB.SendAsync(request, AbortToken);

        // then
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        _network.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task should_list_each_discovered_instance_of_a_node_with_its_address_port_and_tags()
    {
        // given: two instances of node B, one with a port and tags, and one whose address is not callable
        _discoveryA.Set(
            new DashboardNode
            {
                Id = "node-b-1",
                Name = "node-b",
                Address = "https://node-b-1",
                Port = 8443,
                Tags = "zone=eu-1, canary ,,",
            },
            new DashboardNode
            {
                Id = "node-b-2",
                Name = "node-b",
                Address = "https://node-b-2",
                Port = 0,
                Tags = string.Empty,
            },
            new DashboardNode
            {
                Id = "node-b-3",
                Name = "node-b",
                Address = "ftp://node-b-3",
                Port = 0,
                Tags = "ignored",
            }
        );
        await using var nodeA = await _StartAAsync();
        using var client = MessagingCommandHost.Client(nodeA);
        var cookie = await MessagingCommandHost.SignInAsync(client, "viewer", AbortToken);

        // when
        using var response = await MessagingCommandHost.GetAsync(client, $"{_Api}/nodes", cookie, AbortToken);

        // then: the callable instances, in discovery order; this node has none, since discovery does not list it
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var items = (await MessagingCommandHost.ReadAsync(response, AbortToken)).GetProperty("items");
        items[0].GetProperty("isLocal").GetBoolean().Should().BeTrue();
        items[0].TryGetProperty("instances", out _).Should().BeFalse();
        var instances = items[1].GetProperty("instances");
        instances.GetArrayLength().Should().Be(2);
        instances[0].GetProperty("address").GetString().Should().Be("https://node-b-1");
        instances[0].GetProperty("port").GetInt32().Should().Be(8443);
        instances[0]
            .GetProperty("tags")
            .EnumerateArray()
            .Select(static tag => tag.GetString())
            .Should()
            .Equal("zone=eu-1", "canary");
        instances[1].GetProperty("address").GetString().Should().Be("https://node-b-2");
        instances[1].GetProperty("port").GetInt32().Should().Be(0);
        instances[1].GetProperty("tags").GetArrayLength().Should().Be(0);
        _network.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task should_fold_two_instances_of_one_node_into_one_needs_you_item_when_neither_answers()
    {
        // given: discovery lists two instances of node B, neither of which answers
        _discoveryA.Set(
            ForwardingHost.Entry("node-b", "https://node-b-1", id: "node-b-1"),
            ForwardingHost.Entry("node-b", "https://node-b-2", id: "node-b-2")
        );
        await using var nodeA = await _StartAAsync();
        using var client = MessagingCommandHost.Client(nodeA);
        var cookie = await MessagingCommandHost.SignInAsync(client, "ops", AbortToken);

        // when
        var items = await _NeedsYouAsync(client, cookie);

        // then
        items
            .Where(item => item.Id.StartsWith("node-state:", StringComparison.Ordinal))
            .Should()
            .ContainSingle()
            .Which.Should()
            .Be(("node-state:node-b", "Node node-b is not answering"));
        _network.Calls.Select(call => call.Uri.Host).Distinct().Should().BeEquivalentTo("node-b-1", "node-b-2");
    }

    [Fact]
    public async Task should_list_both_nodes_needs_you_labelled_and_ask_node_b_once_in_30_seconds()
    {
        // given
        await using var nodeB = await _StartBAsync();
        await using var nodeA = await _StartAAsync();
        await MessagingCommandHost.InboxFailureAsync(
            nodeA.Services.GetRequiredService<IDataStorage>(),
            "order-a",
            AbortToken
        );
        await MessagingCommandHost.InboxFailureAsync(
            nodeB.Services.GetRequiredService<IDataStorage>(),
            "order-b",
            AbortToken
        );
        using var client = MessagingCommandHost.Client(nodeA);
        var cookie = await MessagingCommandHost.SignInAsync(client, "ops", AbortToken);

        // when
        var first = await _NeedsYouAsync(client, cookie);
        var second = await _NeedsYouAsync(client, cookie);
        var askedWithin30Seconds = _AttentionCalls();
        _time.Advance(TimeSpan.FromSeconds(31));
        await _NeedsYouAsync(client, cookie);

        // then
        first.Should().Contain(item => item.Title.EndsWith(" (node node-a)", StringComparison.Ordinal));
        first
            .Should()
            .Contain(item =>
                item.Title.EndsWith(" (node node-b)", StringComparison.Ordinal)
                && item.Id.StartsWith("node-b:", StringComparison.Ordinal)
            );
        second.Should().BeEquivalentTo(first);
        askedWithin30Seconds.Should().Be(1);
        _AttentionCalls().Should().Be(2);
    }

    [Fact]
    public async Task should_scope_consumer_target_id_to_its_node_on_local_and_forwarded_needs_you_items()
    {
        // given
        await using var nodeB = await _StartBAsync();
        await using var nodeA = await _StartAAsync();
        await MessagingCommandHost.InboxFailureAsync(
            nodeA.Services.GetRequiredService<IDataStorage>(),
            "order-a",
            AbortToken
        );
        await MessagingCommandHost.InboxFailureAsync(
            nodeB.Services.GetRequiredService<IDataStorage>(),
            "order-b",
            AbortToken
        );
        using var client = MessagingCommandHost.Client(nodeA);
        var cookie = await MessagingCommandHost.SignInAsync(client, "ops", AbortToken);

        // when
        var module = await _NeedsYouModuleAsync(client, cookie);
        var items = module.GetProperty("items").EnumerateArray().ToArray();

        // then
        items
            .Should()
            .ContainSingle(item =>
                item.GetProperty("title").GetString()!.EndsWith(" (node node-a)", StringComparison.Ordinal)
            )
            .Which.GetProperty("target")
            .GetProperty("id")
            .GetString()
            .Should()
            .Be($"node-a~{MessagingRows.Consumer}");
        items
            .Should()
            .ContainSingle(item =>
                item.GetProperty("title").GetString()!.EndsWith(" (node node-b)", StringComparison.Ordinal)
            )
            .Which.GetProperty("target")
            .GetProperty("id")
            .GetString()
            .Should()
            .Be($"node-b~{MessagingRows.Consumer}");
    }

    [Fact]
    public async Task should_forward_peer_unavailable_sources_and_not_cache_incomplete_attention_answers()
    {
        // given: node B answers 200 OK with an unavailable store
        _network.Answer("node-b", request =>
            request.RequestUri!.AbsolutePath.EndsWith("/peer/attention", StringComparison.Ordinal)
                ? new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """{"items":[],"unavailableSources":["billing"]}""",
                        System.Text.Encoding.UTF8,
                        "application/json"
                    ),
                }
                : null
        );
        await using var nodeA = await _StartAAsync();
        using var client = MessagingCommandHost.Client(nodeA);
        var cookie = await MessagingCommandHost.SignInAsync(client, "ops", AbortToken);

        // when: Needs you is read twice within the 30-second cache lifetime
        var first = await _NeedsYouModuleAsync(client, cookie);
        var second = await _NeedsYouModuleAsync(client, cookie);

        // then: peer unavailable source is prefixed with the node name, and the incomplete answer was not cached
        first
            .GetProperty("unavailable")
            .EnumerateArray()
            .Select(static source => source.GetString())
            .Should()
            .Contain("billing on node node-b");
        second
            .GetProperty("unavailable")
            .EnumerateArray()
            .Select(static source => source.GetString())
            .Should()
            .Contain("billing on node node-b");
        _AttentionCalls().Should().Be(2);
    }

    [Fact]
    public async Task should_evict_a_departed_peer_from_the_attention_cache()
    {
        // given: node B and node C are both discovered so node B leaving exercises departed-peer pruning
        _discoveryA.Set(
            ForwardingHost.Entry("node-b", "https://node-b"),
            ForwardingHost.Entry("node-c", "https://node-c")
        );
        await using var nodeB = await _StartBAsync();
        await using var nodeC = await ForwardingHost.StartAsync(
            "node-c",
            _network,
            new StaticDiscovery(),
            _time,
            new RecordingOperatorLog(),
            AbortToken
        );
        _network.Add("node-c", nodeC);
        await using var nodeA = await _StartAAsync();
        using var client = MessagingCommandHost.Client(nodeA);
        var cookie = await MessagingCommandHost.SignInAsync(client, "ops", AbortToken);
        await _NeedsYouAsync(client, cookie);
        _AttentionCalls("node-b").Should().Be(1);
        _AttentionCalls("node-c").Should().Be(1);

        // when: node B leaves discovery while node C stays, Needs you runs, then node B returns within 30 seconds
        _discoveryA.Set(ForwardingHost.Entry("node-c", "https://node-c"));
        _time.Advance(PeerDirectory.DiscoveryLifetime + TimeSpan.FromSeconds(1));
        await _NeedsYouAsync(client, cookie);

        _discoveryA.Set(
            ForwardingHost.Entry("node-b", "https://node-b"),
            ForwardingHost.Entry("node-c", "https://node-c")
        );
        _time.Advance(PeerDirectory.DiscoveryLifetime + TimeSpan.FromSeconds(1));
        await _NeedsYouAsync(client, cookie);

        // then: node B's cached answer was evicted while node C's stayed cached
        _AttentionCalls("node-b").Should().Be(2);
        _AttentionCalls("node-c").Should().Be(1);
    }

    [Theory]
    [InlineData("""{"items":null}""", """{"rows":null}""", "null", "null")]
    [InlineData(
        """{"items":[],"unavailableSources":null}""",
        """{"rows":[],"unavailableSources":null}""",
        """[{"target":null,"title":"x"}]""",
        """[{"target":null,"commandId":"messaging.re-execute","allowed":true}]"""
    )]
    [InlineData("""{"items":[null]}""", """{"rows":[null]}""", "[null]", "[null]")]
    [InlineData(
        """{"items":[],"unavailableSources":[null]}""",
        """{"rows":[],"unavailableSources":[null]}""",
        "[null]",
        "[null]"
    )]
    public async Task should_treat_peer_fan_out_answers_with_null_lists_or_elements_as_unreadable_without_caching(
        string attentionBody,
        string traceBody,
        string resolveBody,
        string allowedBody
    )
    {
        // given: node B answers 200 OK with null lists or null elements while node C is healthy
        _discoveryA.Set(
            ForwardingHost.Entry("node-b", "https://node-b"),
            ForwardingHost.Entry("node-c", "https://node-c")
        );
        _network.Answer("node-b", request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            var payload =
                path.EndsWith("/peer/attention", StringComparison.Ordinal) ? attentionBody
                : path.EndsWith("/peer/trace", StringComparison.Ordinal) ? traceBody
                : path.EndsWith("/peer/resolve", StringComparison.Ordinal) ? resolveBody
                : path.EndsWith("/peer/allowed", StringComparison.Ordinal) ? allowedBody
                : null;

            return payload is null
                ? null
                : new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(payload, System.Text.Encoding.UTF8, "application/json"),
                };
        });
        await using var nodeC = await ForwardingHost.StartAsync(
            "node-c",
            _network,
            new StaticDiscovery(),
            _time,
            new RecordingOperatorLog(),
            AbortToken
        );
        _network.Add("node-c", nodeC);
        await using var nodeA = await _StartAAsync();

        var storageC = nodeC.Services.GetRequiredService<IDataStorage>();
        var rowC = await storageC.StoreMessageAsync(
            MessagingRows.Name,
            new Message(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    [Headers.MessageId] = "order-null-1",
                    [Headers.MessageName] = MessagingRows.Name,
                    [Headers.CorrelationId] = "corr-null-1",
                },
                new { Order = 1 }
            ),
            cancellationToken: AbortToken
        );
        await MessagingCommandHost.InboxFailureAsync(storageC, "order-null-fail", AbortToken);

        using var client = MessagingCommandHost.Client(nodeA);
        var cookie = await MessagingCommandHost.SignInAsync(client, "ops", AbortToken);

        // when: each fan-out runs (Needs you and Resolve run twice to prove broken answers are never cached)
        var needsYou = await _NeedsYouModuleAsync(client, cookie);
        _ = await _NeedsYouModuleAsync(client, cookie);

        using var traceResponse = await MessagingCommandHost.PostAsync(
            client,
            "/headless/api/trace",
            new { correlationId = "corr-null-1" },
            cookie,
            AbortToken
        );
        using var resolveFirst = await MessagingCommandHost.PostAsync(
            client,
            "/headless/api/resolve",
            new { query = rowC.StorageId.ToString("D") },
            cookie,
            AbortToken
        );
        using var resolveSecond = await MessagingCommandHost.PostAsync(
            client,
            "/headless/api/resolve",
            new { query = rowC.StorageId.ToString("D") },
            cookie,
            AbortToken
        );
        using var allowedResponse = await MessagingCommandHost.GetAsync(
            client,
            $"{_Commands}/allowed?kind=received&id={Uri.EscapeDataString($"node-b~primary~{Guid.NewGuid():D}")}",
            cookie,
            AbortToken
        );

        // then: every fan-out returns 200 with node C's data, reports node B unreadable, and caches nothing from node B
        needsYou
            .GetProperty("unavailable")
            .EnumerateArray()
            .Select(static s => s.GetString())
            .Should()
            .Contain("Node node-b sent an answer this node cannot read.");
        _AttentionCalls("node-b").Should().Be(2);

        traceResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var traceMessaging = (await MessagingCommandHost.ReadAsync(traceResponse, AbortToken))
            .GetProperty("modules")
            .EnumerateArray()
            .Single(module =>
                string.Equals(
                    module.GetProperty("id").GetString(),
                    MessagingDashboardOptions.ModuleId,
                    StringComparison.Ordinal
                )
            );
        traceMessaging
            .GetProperty("unavailable")
            .EnumerateArray()
            .Select(static s => s.GetString())
            .Should()
            .Contain("Node node-b sent an answer this node cannot read.");

        resolveFirst.StatusCode.Should().Be(HttpStatusCode.OK);
        resolveSecond.StatusCode.Should().Be(HttpStatusCode.OK);
        _network
            .Calls.Count(call =>
                string.Equals(call.Uri.Host, "node-b", StringComparison.Ordinal)
                && call.Uri.AbsolutePath.EndsWith("/peer/resolve", StringComparison.Ordinal)
            )
            .Should()
            .Be(2);

        allowedResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var allowedCmd = (await MessagingCommandHost.ReadAsync(allowedResponse, AbortToken))
            .GetProperty("objects")[0]
            .GetProperty("commands")
            .EnumerateArray()
            .First();
        allowedCmd.GetProperty("allowed").GetBoolean().Should().BeFalse();
        allowedCmd
            .GetProperty("disabledReason")
            .GetString()
            .Should()
            .Be("Node node-b sent an answer this node cannot read.");
    }

    [Theory]
    [InlineData("""{"count":1,"sample":null,"highWaterMark":"m1"}""", """{"rows":null}""")]
    [InlineData("""{"count":1,"sample":[null],"highWaterMark":"m1"}""", """{"rows":[null]}""")]
    public async Task should_treat_peer_operation_answers_with_null_lists_or_elements_as_unreadable(
        string scopeBody,
        string chunkBody
    )
    {
        // given: node B answers 200 OK with null list or null element on Operation scope and chunk
        _network.Answer("node-b", request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            var payload =
                path.EndsWith("/scope", StringComparison.Ordinal) ? scopeBody
                : path.EndsWith("/chunk", StringComparison.Ordinal) ? chunkBody
                : null;

            return payload is null
                ? null
                : new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(payload, System.Text.Encoding.UTF8, "application/json"),
                };
        });
        await using var nodeA = await _StartAAsync();
        var forwarding = nodeA.Services.GetRequiredService<MessagingForwarding>();
        var peer = (await forwarding.Directory.FindAsync("node-b", AbortToken))!;
        var user = new System.Security.Claims.ClaimsPrincipal(
            new System.Security.Claims.ClaimsIdentity([new("name", "ops")], "test")
        );

        // when / then: both throw PeerUnavailableException naming the unreadable answer, never NullReferenceException
        var prepareAct = () =>
            forwarding.PrepareOnPeerAsync(
                peer,
                new DashboardOperationScopeRequest
                {
                    CommandId = MessagingCommands.ReExecuteId,
                    Filter = System.Text.Json.JsonSerializer.SerializeToElement(new { node = "node-b" }),
                    CountLimit = 100,
                    SampleSize = 5,
                    User = user,
                    CanReadPayload = false,
                },
                AbortToken
            );
        var chunkAct = () =>
            forwarding.RunChunkOnPeerAsync(
                peer,
                new DashboardOperationChunkRequest
                {
                    CommandId = MessagingCommands.ReExecuteId,
                    Filter = System.Text.Json.JsonSerializer.SerializeToElement(new { node = "node-b" }),
                    HighWaterMark = "m1",
                    Cursor = null,
                    ChunkSize = 50,
                    User = user,
                    CanReadPayload = false,
                },
                AbortToken
            );

        (await FluentActions.Awaiting(prepareAct).Should().ThrowAsync<PeerUnavailableException>())
            .Which.Message.Should()
            .Contain("cannot read");
        (await FluentActions.Awaiting(chunkAct).Should().ThrowAsync<PeerUnavailableException>())
            .Which.Message.Should()
            .Contain("cannot read");
    }

    [Fact]
    public async Task should_answer_400_with_peers_text_and_request_param_when_peer_refuses_a_forwarded_operation_confirm()
    {
        // given: two nodes where node B refuses an Operation filter naming an unknown store
        await using var nodeB = await _StartBAsync(options =>
            options.ForwardedAccess = DashboardForwardedAccess.Operate
        );
        await using var nodeA = await _StartAAsync();
        var module = nodeA.Services.GetRequiredService<MessagingModule>();
        var user = new System.Security.Claims.ClaimsPrincipal(
            new System.Security.Claims.ClaimsIdentity(
                [new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.Name, "ops")],
                "test"
            )
        );

        // when: PrepareAsync is called directly, and confirm is called over HTTP
        var prepareAct = () =>
            module.PrepareAsync(
                new DashboardOperationScopeRequest
                {
                    CommandId = MessagingCommands.ReExecuteId,
                    Filter = System.Text.Json.JsonSerializer.SerializeToElement(
                        new { node = "node-b", store = "missing-store" }
                    ),
                    CountLimit = 100,
                    SampleSize = 5,
                    User = user,
                    CanReadPayload = false,
                },
                AbortToken
            );
        var thrown = (await FluentActions.Awaiting(prepareAct).Should().ThrowAsync<ArgumentException>()).Which;

        using var client = MessagingCommandHost.Client(nodeA);
        var cookie = await MessagingCommandHost.SignInAsync(client, "ops", AbortToken);
        using var confirm = await MessagingCommandHost.PostAsync(
            client,
            $"{_Commands}/{MessagingCommands.ReExecuteId}/confirm",
            new { filter = new { node = "node-b", store = "missing-store" }, reason = "re-execute" },
            cookie,
            AbortToken
        );

        // then: the thrown ArgumentException names "request", and HTTP 400 shows the peer's text without "Parameter"
        thrown.ParamName.Should().Be("request");
        confirm.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var detail = await _DetailAsync(confirm);
        detail.Should().Contain("missing-store").And.NotContain("Parameter");
    }

    [Fact]
    public async Task should_keep_other_peers_working_when_one_peer_answers_200_with_non_json_on_fan_outs()
    {
        // given: discovery lists node B (returning a 200 HTML proxy page) and node C (healthy with a correlated failure)
        _discoveryA.Set(
            ForwardingHost.Entry("node-b", "https://node-b"),
            ForwardingHost.Entry("node-c", "https://node-c")
        );
        _network.Answer("node-b", _ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                "<html><body>Proxy maintenance page</body></html>",
                System.Text.Encoding.UTF8,
                "text/html"
            ),
        });
        var logC = new RecordingOperatorLog();
        await using var nodeC = await ForwardingHost.StartAsync(
            "node-c",
            _network,
            new StaticDiscovery(),
            _time,
            logC,
            AbortToken
        );
        _network.Add("node-c", nodeC);
        await using var nodeA = await _StartAAsync();

        var storageC = nodeC.Services.GetRequiredService<IDataStorage>();
        var rowC = await storageC.StoreMessageAsync(
            MessagingRows.Name,
            new Message(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    [Headers.MessageId] = "order-c-1",
                    [Headers.MessageName] = MessagingRows.Name,
                    [Headers.CorrelationId] = "corr-html-1",
                },
                new { Order = 1 }
            ),
            cancellationToken: AbortToken
        );
        await MessagingCommandHost.InboxFailureAsync(storageC, "order-c-fail", AbortToken);

        using var client = MessagingCommandHost.Client(nodeA);
        var cookie = await MessagingCommandHost.SignInAsync(client, "ops", AbortToken);

        // when: Needs you, Trace, Resolve, and Allowed run against both peers
        var needsYou = await _NeedsYouModuleAsync(client, cookie);

        using var traceResponse = await MessagingCommandHost.PostAsync(
            client,
            "/headless/api/trace",
            new { correlationId = "corr-html-1" },
            cookie,
            AbortToken
        );
        using var resolveResponse = await MessagingCommandHost.PostAsync(
            client,
            "/headless/api/resolve",
            new { query = rowC.StorageId.ToString("D") },
            cookie,
            AbortToken
        );
        using var allowedResponse = await MessagingCommandHost.GetAsync(
            client,
            $"{_Commands}/allowed?kind=received&id={Uri.EscapeDataString($"node-b~primary~{Guid.NewGuid():D}")}",
            cookie,
            AbortToken
        );

        // then: every fan-out succeeds with node C's data and names node B's unreadable answer cleanly
        needsYou
            .GetProperty("items")
            .EnumerateArray()
            .Should()
            .Contain(item =>
                item.GetProperty("title").GetString()!.EndsWith(" (node node-c)", StringComparison.Ordinal)
            );
        needsYou
            .GetProperty("unavailable")
            .EnumerateArray()
            .Select(static s => s.GetString())
            .Should()
            .Contain("Node node-b sent an answer this node cannot read.");

        traceResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var traceBody = await MessagingCommandHost.ReadAsync(traceResponse, AbortToken);
        var traceMessaging = traceBody
            .GetProperty("modules")
            .EnumerateArray()
            .Single(module =>
                string.Equals(
                    module.GetProperty("id").GetString(),
                    MessagingDashboardOptions.ModuleId,
                    StringComparison.Ordinal
                )
            );
        traceBody
            .GetProperty("rows")
            .EnumerateArray()
            .Select(row => row.GetProperty("target").GetProperty("id").GetString())
            .Should()
            .Contain($"node-c~primary~{rowC.StorageId:D}");
        traceMessaging
            .GetProperty("unavailable")
            .EnumerateArray()
            .Select(static s => s.GetString())
            .Should()
            .Contain("Node node-b sent an answer this node cannot read.");

        resolveResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var resolveMessaging = (await MessagingCommandHost.ReadAsync(resolveResponse, AbortToken))
            .GetProperty("modules")
            .EnumerateArray()
            .Single(module =>
                string.Equals(
                    module.GetProperty("id").GetString(),
                    MessagingDashboardOptions.ModuleId,
                    StringComparison.Ordinal
                )
            );
        resolveMessaging
            .GetProperty("items")
            .EnumerateArray()
            .Select(item => item.GetProperty("target").GetProperty("id").GetString())
            .Should()
            .Contain($"node-c~primary~{rowC.StorageId:D}");

        allowedResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var allowedCmd = (await MessagingCommandHost.ReadAsync(allowedResponse, AbortToken))
            .GetProperty("objects")[0]
            .GetProperty("commands")
            .EnumerateArray()
            .First();
        allowedCmd.GetProperty("allowed").GetBoolean().Should().BeFalse();
        allowedCmd
            .GetProperty("disabledReason")
            .GetString()
            .Should()
            .Be("Node node-b sent an answer this node cannot read.");
    }

    [Fact]
    public async Task should_run_every_chunk_on_node_b_when_an_operation_selects_rows_on_node_b()
    {
        // given
        const int rowCount = 3;
        await using var nodeB = await _StartBAsync(options =>
            options.ForwardedAccess = DashboardForwardedAccess.Operate
        );
        await using var nodeA = await _StartAAsync();
        var storageA = nodeA.Services.GetRequiredService<IDataStorage>();
        var storageB = nodeB.Services.GetRequiredService<IDataStorage>();

        for (var i = 0; i < rowCount; i++)
        {
            await MessagingCommandHost.InboxFailureAsync(
                storageB,
                "order-" + i.ToString(CultureInfo.InvariantCulture),
                AbortToken
            );
        }

        await MessagingCommandHost.InboxFailureAsync(storageA, "order-local", AbortToken);
        using var client = MessagingCommandHost.Client(nodeA);
        var cookie = await MessagingCommandHost.SignInAsync(client, "ops", AbortToken);

        // when
        using var confirm = await MessagingCommandHost.PostAsync(
            client,
            $"{_Commands}/{MessagingCommands.ReExecuteId}/confirm",
            new { filter = new { node = "node-b", status = "Failed" }, reason = "card processor recovered" },
            cookie,
            AbortToken
        );
        confirm.StatusCode.Should().Be(HttpStatusCode.OK);
        var scope = await MessagingCommandHost.ReadAsync(confirm, AbortToken);
        scope.GetProperty("count").GetInt64().Should().Be(rowCount);
        var token = scope.GetProperty("token").GetString()!;
        var done = 0;
        string? cursor = null;

        do
        {
            using var chunk = await MessagingCommandHost.PostAsync(
                client,
                $"{_Commands}/{MessagingCommands.ReExecuteId}/chunks",
                new
                {
                    token,
                    cursor,
                    confirmed = true,
                    typedCount = rowCount,
                },
                cookie,
                AbortToken
            );
            chunk.StatusCode.Should().Be(HttpStatusCode.OK);
            var answer = await MessagingCommandHost.ReadAsync(chunk, AbortToken);
            done += answer
                .GetProperty("rows")
                .EnumerateArray()
                .Count(row => string.Equals(row.GetProperty("outcome").GetString(), "done", StringComparison.Ordinal));
            // The last chunk answers done and carries no cursor.
            cursor = answer.TryGetProperty("nextCursor", out var next) ? next.GetString() : null;
        } while (cursor is not null);

        // then
        done.Should().Be(rowCount);
        var chunks = _logB.Entries.Where(entry => entry.Action == OperatorLogAction.OperationChunk).ToList();
        chunks.Should().NotBeEmpty().And.OnlyContain(entry => entry.Actor == "ops via node-a");
        chunks.Sum(entry => entry.Done).Should().Be(rowCount);
        // Node A's shell records the chunks its operator ran; every row they name is node B's.
        _logA
            .Entries.Where(entry => entry.Action == OperatorLogAction.OperationChunk)
            .SelectMany(entry => entry.Ids)
            .Should()
            .HaveCount(rowCount)
            .And.OnlyContain(id => id.StartsWith("node-b~", StringComparison.Ordinal));
        (await _ReceivedCountAsync(storageB)).Should().Be(2 * rowCount);
        (await _ReceivedCountAsync(storageA)).Should().Be(1);
    }

    [Theory]
    [InlineData("down", HttpStatusCode.BadGateway, "not-answering", "Node node-b is not answering")]
    [InlineData(
        "policy-denied",
        HttpStatusCode.BadGateway,
        "policy-denied",
        "Node node-b denied this node by its forwarding policy"
    )]
    [InlineData("500", HttpStatusCode.BadGateway, null, "Node node-b failed to run the command (500).")]
    [InlineData("500-detail", HttpStatusCode.BadGateway, null, "Disk full on node-b")]
    [InlineData("unreadable", HttpStatusCode.BadGateway, null, "Node node-b sent an answer this node cannot read.")]
    public async Task should_map_peer_failure_to_502_problem_without_logging_on_forwarded_operation_confirm(
        string failure,
        HttpStatusCode expectedStatus,
        string? expectedState,
        string expectedDetail
    )
    {
        // given
        await using var nodeA = await _StartAAsync();
        _ConfigurePeerFailure(failure);
        using var client = MessagingCommandHost.Client(nodeA);
        var cookie = await MessagingCommandHost.SignInAsync(client, "ops", AbortToken);

        // when
        using var confirm = await MessagingCommandHost.PostAsync(
            client,
            $"{_Commands}/{MessagingCommands.ReExecuteId}/confirm",
            new { filter = new { node = "node-b", status = "Failed" }, reason = "card processor recovered" },
            cookie,
            AbortToken
        );

        // then
        confirm.StatusCode.Should().Be(expectedStatus);
        (await _DetailAsync(confirm)).Should().Be(expectedDetail);
        _AssertNodeStateHeader(confirm, expectedState);
        _logA.Entries.Should().BeEmpty();
    }

    [Theory]
    [InlineData("down", HttpStatusCode.BadGateway, "not-answering", "Node node-b is not answering", true)]
    [InlineData(
        "policy-denied",
        HttpStatusCode.Conflict,
        null,
        "Node node-b denied this node by its forwarding policy",
        false
    )]
    [InlineData("500", HttpStatusCode.BadGateway, null, "Node node-b failed to run the command (500).", true)]
    [InlineData(
        "unreadable",
        HttpStatusCode.BadGateway,
        null,
        "Node node-b sent an answer this node cannot read.",
        true
    )]
    public async Task should_map_peer_failure_on_forwarded_operation_chunk_and_log_only_when_rows_may_have_changed(
        string failure,
        HttpStatusCode expectedStatus,
        string? expectedState,
        string expectedDetail,
        bool logsFailedChunk
    )
    {
        // given: confirm succeeds while node B is reachable, then node B fails before the first chunk runs
        await using var nodeB = await _StartBAsync(options =>
            options.ForwardedAccess = DashboardForwardedAccess.Operate
        );
        await using var nodeA = await _StartAAsync();
        await MessagingCommandHost.InboxFailureAsync(
            nodeB.Services.GetRequiredService<IDataStorage>(),
            "order-1",
            AbortToken
        );
        using var client = MessagingCommandHost.Client(nodeA);
        var cookie = await MessagingCommandHost.SignInAsync(client, "ops", AbortToken);

        using var confirm = await MessagingCommandHost.PostAsync(
            client,
            $"{_Commands}/{MessagingCommands.ReExecuteId}/confirm",
            new { filter = new { node = "node-b", status = "Failed" }, reason = "card processor recovered" },
            cookie,
            AbortToken
        );
        confirm.StatusCode.Should().Be(HttpStatusCode.OK);
        var token = (await MessagingCommandHost.ReadAsync(confirm, AbortToken)).GetProperty("token").GetString()!;

        _ConfigurePeerFailure(failure);

        // when
        using var chunk = await MessagingCommandHost.PostAsync(
            client,
            $"{_Commands}/{MessagingCommands.ReExecuteId}/chunks",
            new
            {
                token,
                cursor = (string?)null,
                confirmed = true,
                typedCount = 1,
            },
            cookie,
            AbortToken
        );

        // then
        chunk.StatusCode.Should().Be(expectedStatus);
        (await _DetailAsync(chunk)).Should().Be(expectedDetail);
        _AssertNodeStateHeader(chunk, expectedState);

        if (logsFailedChunk)
        {
            _logA.Entries.Should().HaveCount(2);
            var chunkLog = _logA.Entries[^1];
            chunkLog.Action.Should().Be(OperatorLogAction.OperationChunk);
            chunkLog.Failed.Should().Be(CommandRules.ChunkSize);
        }
        else
        {
            _logA.Entries.Should().ContainSingle().Which.Action.Should().Be(OperatorLogAction.OperationConfirmed);
        }
    }

    [Theory]
    [InlineData("down", HttpStatusCode.BadGateway, "not-answering", "Node node-b is not answering")]
    [InlineData(
        "policy-denied",
        HttpStatusCode.BadGateway,
        "policy-denied",
        "Node node-b denied this node by its forwarding policy"
    )]
    [InlineData("500", HttpStatusCode.BadGateway, null, "Node node-b answered 500.")]
    [InlineData("500-detail", HttpStatusCode.BadGateway, null, "Disk full on node-b")]
    [InlineData("unreadable", HttpStatusCode.BadGateway, null, "Node node-b sent an answer this node cannot read.")]
    [InlineData("400", HttpStatusCode.BadRequest, null, "Unknown message kind.")]
    [InlineData("400-blank-detail", HttpStatusCode.BadRequest, null, "Node node-b refused the request as invalid.")]
    public async Task should_map_peer_failure_and_400_on_forwarded_payload_read(
        string failure,
        HttpStatusCode expectedStatus,
        string? expectedState,
        string expectedDetail
    )
    {
        // given
        await using var nodeA = await _StartAAsync();
        _ConfigurePeerFailure(failure);
        using var client = MessagingCommandHost.Client(nodeA);
        var cookie = await MessagingCommandHost.SignInAsync(client, "ops", AbortToken);
        var id = Uri.EscapeDataString($"node-b~primary~{Guid.NewGuid():D}");

        // when
        using var response = await MessagingCommandHost.GetAsync(
            client,
            $"/headless/api/payload?module=messaging&kind=received&id={id}",
            cookie,
            AbortToken
        );

        // then
        response.StatusCode.Should().Be(expectedStatus);
        (await _DetailAsync(response)).Should().Be(expectedDetail);
        _AssertNodeStateHeader(response, expectedState);
        _logA.Entries.Should().BeEmpty();
    }

    private void _ConfigurePeerFailure(string failure)
    {
        switch (failure)
        {
            case "down":
                _network.Remove("node-b");
                break;
            case "policy-denied":
                _network.Answer("node-b", _ =>
                {
                    var response = new HttpResponseMessage(HttpStatusCode.Forbidden);
                    response.Headers.TryAddWithoutValidation(
                        ForwardingProtocol.RefusalHeader,
                        ForwardingProtocol.RefusalPolicy
                    );

                    return response;
                });
                break;
            case "500":
                _network.Answer("node-b", _ => new HttpResponseMessage(HttpStatusCode.InternalServerError));
                break;
            case "500-detail":
                _network.Answer("node-b", _ => new HttpResponseMessage(HttpStatusCode.InternalServerError)
                {
                    Content = new StringContent(
                        """{"detail":"Disk full on node-b"}""",
                        System.Text.Encoding.UTF8,
                        "application/problem+json"
                    ),
                });
                break;
            case "unreadable":
                _network.Answer("node-b", _ => new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        "<html><body>Proxy maintenance page</body></html>",
                        System.Text.Encoding.UTF8,
                        "text/html"
                    ),
                });
                break;
            case "400":
                _network.Answer("node-b", _ => new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent(
                        """{"detail":"Unknown message kind."}""",
                        System.Text.Encoding.UTF8,
                        "application/problem+json"
                    ),
                });
                break;
            case "400-blank-detail":
                _network.Answer("node-b", _ => new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent(
                        """{"detail":" "}""",
                        System.Text.Encoding.UTF8,
                        "application/problem+json"
                    ),
                });
                break;
            default:
                throw new InvalidOperationException($"Unknown failure mode '{failure}'.");
        }
    }

    private static void _AssertNodeStateHeader(HttpResponseMessage response, string? expectedState)
    {
        if (expectedState is null)
        {
            response.Headers.Contains(ForwardingProtocol.NodeStateHeader).Should().BeFalse();
        }
        else
        {
            response.Headers.GetValues(ForwardingProtocol.NodeStateHeader).Should().Equal(expectedState);
        }
    }

    [Theory]
    [InlineData("https://node-b/orders")]
    [InlineData("https://node-b/orders/")]
    public async Task should_preserve_a_peer_address_base_path_and_verify_the_signature(string peerAddress)
    {
        // given: node B is hosted behind UsePathBase("/orders") and discovered with that path prefix
        _discoveryA.Set(ForwardingHost.Entry("node-b", peerAddress));
        string? observedPathBase = null;
        await using var nodeB = await ForwardingHost.StartAsync(
            "node-b",
            _network,
            _discoveryB,
            _time,
            _logB,
            AbortToken,
            configure: services =>
                services.AddSingleton<IStartupFilter>(
                    new PathBaseStartupFilter("/orders", pathBase => observedPathBase = pathBase)
                )
        );
        _network.Add("node-b", nodeB);
        var rowOnB = await MessagingCommandHost.InboxFailureAsync(
            nodeB.Services.GetRequiredService<IDataStorage>(),
            "order-subpath",
            AbortToken
        );
        await using var nodeA = await _StartAAsync();
        using var client = MessagingCommandHost.Client(nodeA);
        var cookie = await MessagingCommandHost.SignInAsync(client, "ops", AbortToken);

        // when
        using var response = await MessagingCommandHost.GetAsync(
            client,
            $"{_Api}/received?node=node-b",
            cookie,
            AbortToken
        );

        // then: the forwarded URI kept /orders in front of /headless/api/messaging and passed signature verification
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync(AbortToken)).Should().Contain(rowOnB.StorageId.ToString("D"));
        _network
            .Calls.Should()
            .ContainSingle()
            .Which.Uri.AbsolutePath.Should()
            .Be("/orders/headless/api/messaging/received");
        observedPathBase.Should().Be("/orders");
    }

    [Fact]
    public async Task should_refuse_path_traversal_outside_module_api_when_peer_address_has_a_base_path()
    {
        // given
        _discoveryA.Set(ForwardingHost.Entry("node-b", "https://node-b/orders"));
        await using var nodeA = await _StartAAsync();
        var directory = nodeA.Services.GetRequiredService<PeerDirectory>();
        var forwardingClient = nodeA.Services.GetRequiredService<ForwardingClient>();
        var peer = (await directory.GetPeersAsync(AbortToken)).Single();

        // when
        var act = () =>
            forwardingClient.SendAsync(
                peer,
                MessagingDashboardOptions.ModuleId,
                "node-a",
                HttpMethod.Get,
                "/../../other",
                user: null,
                operate: false,
                payload: false,
                json: null,
                AbortToken
            );

        // then
        await act.Should().ThrowAsync<InvalidOperationException>();
        _network.Calls.Should().BeEmpty();
    }

    [Theory]
    [InlineData("https://:pass@node-b/orders", 0, "/orders")]
    [InlineData("https://:pass@node-b/orders", 8443, "/orders")]
    [InlineData("https://user:pass@node-b", 0, "")]
    [InlineData("https://user:pass@node-b", 8443, "")]
    public async Task should_strip_user_info_from_discovered_peer_addresses_on_forwarded_calls(
        string peerAddress,
        int port,
        string pathBase
    )
    {
        // given: discovery lists an address carrying user info, with or without an explicit port and base path
        _discoveryA.Set(
            new DashboardNode
            {
                Id = "node-b-1",
                Name = "node-b",
                Address = peerAddress,
                Port = port,
                Tags = string.Empty,
            }
        );
        await using var nodeB = await ForwardingHost.StartAsync(
            "node-b",
            _network,
            _discoveryB,
            _time,
            _logB,
            AbortToken,
            configure: string.IsNullOrEmpty(pathBase)
                ? null
                : services =>
                    services.AddSingleton<IStartupFilter>(new PathBaseStartupFilter(pathBase, static _ => { }))
        );
        _network.Add("node-b", nodeB);
        var rowOnB = await MessagingCommandHost.InboxFailureAsync(
            nodeB.Services.GetRequiredService<IDataStorage>(),
            "order-userinfo",
            AbortToken
        );
        await using var nodeA = await _StartAAsync();
        using var client = MessagingCommandHost.Client(nodeA);
        var cookie = await MessagingCommandHost.SignInAsync(client, "ops", AbortToken);

        // when
        using var response = await MessagingCommandHost.GetAsync(
            client,
            $"{_Api}/received?node=node-b",
            cookie,
            AbortToken
        );

        // then: the call succeeds with no user info in the request URI
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync(AbortToken)).Should().Contain(rowOnB.StorageId.ToString("D"));
        var call = _network.Calls.Should().ContainSingle().Subject;
        call.Uri.UserInfo.Should().BeEmpty();
        call.Uri.AbsoluteUri.Should().NotContain("pass");
        call.Uri.AbsolutePath.Should().Be(pathBase + "/headless/api/messaging/received");
        if (port > 0)
        {
            call.Uri.Port.Should().Be(port);
        }
    }

    [Fact]
    public async Task should_support_ipv6_peer_addresses_apply_port_to_authority_and_report_unusable_nodes()
    {
        // given: bracketed IPv6, path with port, path with replaced port, and nodes with unusable addresses
        _discoveryA.Set(
            new DashboardNode
            {
                Id = "ipv6-1",
                Name = "ipv6-node",
                Address = "https://[fd00::10]",
                Port = 5000,
                Tags = string.Empty,
            },
            new DashboardNode
            {
                Id = "ipv6-2",
                Name = "ipv6-node",
                Address = "https://[::1]",
                Port = 0,
                Tags = string.Empty,
            },
            new DashboardNode
            {
                Id = "path-1",
                Name = "gateway-node",
                Address = "https://gateway.internal/orders",
                Port = 8443,
                Tags = string.Empty,
            },
            new DashboardNode
            {
                Id = "path-2",
                Name = "gateway-node",
                Address = "https://gateway.internal:5000/orders",
                Port = 9443,
                Tags = string.Empty,
            },
            new DashboardNode
            {
                Id = "bad-1",
                Name = "orders-api",
                Address = "https://",
                Port = 5000,
                Tags = string.Empty,
            },
            new DashboardNode
            {
                Id = "bad-2",
                Name = "unbracketed-ipv6",
                Address = "https://fd00::10",
                Port = 5000,
                Tags = string.Empty,
            },
            new DashboardNode
            {
                Id = "bad-3",
                Name = "ambiguous-ipv6",
                Address = "https://::1:5000",
                Port = 0,
                Tags = string.Empty,
            }
        );
        await using var nodeA = await _StartAAsync();
        var directory = nodeA.Services.GetRequiredService<PeerDirectory>();

        // when
        var peers = await directory.GetPeersAsync(AbortToken);

        // then
        peers.Should().HaveCount(2);
        var ipv6 = peers.Single(p => string.Equals(p.Name, "ipv6-node", StringComparison.Ordinal));
        ipv6.Addresses.Should().Equal(new Uri("https://[fd00::10]:5000/"), new Uri("https://[::1]/"));

        var gateway = peers.Single(p => string.Equals(p.Name, "gateway-node", StringComparison.Ordinal));
        gateway
            .Addresses.Should()
            .Equal(new Uri("https://gateway.internal:8443/orders"), new Uri("https://gateway.internal:9443/orders"));

        directory
            .DiscoveryState.Should()
            .Be(
                "Service discovery lists 5 node(s); it gave no usable address for orders-api, unbracketed-ipv6, ambiguous-ipv6."
            );
    }

    [Fact]
    public async Task should_serve_last_peers_to_concurrent_callers_while_one_refresh_is_in_flight()
    {
        // given: a discovery provider whose second read pauses on a barrier
        var provider = new BarrierDiscovery(
            [ForwardingHost.Entry("node-b", "https://node-b")],
            [ForwardingHost.Entry("node-c", "https://node-c")]
        );
        await using var nodeA = await ForwardingHost.StartAsync(
            "node-a",
            _network,
            _discoveryA,
            _time,
            _logA,
            AbortToken,
            configure: services => services.AddSingleton<INodeDiscoveryProvider>(provider)
        );
        var directory = nodeA.Services.GetRequiredService<PeerDirectory>();

        // Cold read populates the cache with node-b.
        var initial = await directory.GetPeersAsync(AbortToken);
        initial.Should().ContainSingle().Which.Name.Should().Be("node-b");

        // Expire the cache so the next read starts a refresh.
        _time.Advance(PeerDirectory.DiscoveryLifetime + TimeSpan.FromSeconds(1));
        var refreshTask = directory.GetPeersAsync(AbortToken);
        await provider.SecondReadEntered;

        try
        {
            // when: another caller asks for peers while the refresh is still blocked on discovery
            var concurrentTask = directory.GetPeersAsync(AbortToken);

            // then: it gets the last answer immediately without waiting on the in-flight refresh
            concurrentTask.IsCompleted.Should().BeTrue();
            var concurrent = await concurrentTask;
            concurrent.Should().ContainSingle().Which.Name.Should().Be("node-b");
            refreshTask.IsCompleted.Should().BeFalse();
        }
        finally
        {
            provider.ReleaseSecondRead();
        }

        var refreshed = await refreshTask;
        refreshed.Should().ContainSingle().Which.Name.Should().Be("node-c");
    }

    [Fact]
    public async Task should_wait_for_the_first_discovery_read_when_no_last_answer_exists()
    {
        // given: cold start where the first discovery read pauses on a barrier
        var provider = new ColdBarrierDiscovery([ForwardingHost.Entry("node-b", "https://node-b")]);
        await using var nodeA = await ForwardingHost.StartAsync(
            "node-a",
            _network,
            _discoveryA,
            _time,
            _logA,
            AbortToken,
            configure: services => services.AddSingleton<INodeDiscoveryProvider>(provider)
        );
        var directory = nodeA.Services.GetRequiredService<PeerDirectory>();

        var firstTask = directory.GetPeersAsync(AbortToken);
        await provider.Entered;

        try
        {
            // when: a second caller asks before any snapshot exists
            var secondTask = directory.GetPeersAsync(AbortToken);

            // then: it waits for the first read rather than returning an empty snapshot
            secondTask.IsCompleted.Should().BeFalse();

            provider.Release();

            var first = await firstTask;
            var second = await secondTask;
            first.Should().ContainSingle().Which.Name.Should().Be("node-b");
            second.Should().ContainSingle().Which.Name.Should().Be("node-b");
            provider.Calls.Should().Be(1);
        }
        finally
        {
            provider.Release();
        }
    }

    [Fact]
    public async Task should_end_a_hung_discovery_read_at_the_discovery_timeout_and_keep_the_last_answer()
    {
        // given: first read succeeds with node-b, second read hangs until its cancellation token fires
        var provider = new HangingSecondReadDiscovery([ForwardingHost.Entry("node-b", "https://node-b")]);
        await using var nodeA = await ForwardingHost.StartAsync(
            "node-a",
            _network,
            _discoveryA,
            _time,
            _logA,
            AbortToken,
            configure: services => services.AddSingleton<INodeDiscoveryProvider>(provider)
        );
        var directory = nodeA.Services.GetRequiredService<PeerDirectory>();

        var initial = await directory.GetPeersAsync(AbortToken);
        initial.Should().ContainSingle().Which.Name.Should().Be("node-b");

        directory.DiscoveryTimeout = TimeSpan.Zero;
        _time.Advance(PeerDirectory.DiscoveryLifetime + TimeSpan.FromSeconds(1));

        // when: the second read hangs past DiscoveryTimeout
        var afterTimeout = await directory.GetPeersAsync(AbortToken);

        // then: the read ended cleanly, the last answer stays, and DiscoveryState records that discovery did not answer
        afterTimeout.Should().ContainSingle().Which.Name.Should().Be("node-b");
        directory.DiscoveryState.Should().StartWith("Service discovery did not answer (");
    }

    [Fact]
    public async Task should_return_empty_list_on_failed_first_discovery_read_and_recover_after_lifetime()
    {
        // given: first discovery read fails, second read returns node-b
        var provider = new FailFirstReadDiscovery([ForwardingHost.Entry("node-b", "https://node-b")]);
        await using var nodeA = await ForwardingHost.StartAsync(
            "node-a",
            _network,
            _discoveryA,
            _time,
            _logA,
            AbortToken,
            configure: services => services.AddSingleton<INodeDiscoveryProvider>(provider)
        );
        var directory = nodeA.Services.GetRequiredService<PeerDirectory>();

        // when: first read fails
        var first = await directory.GetPeersAsync(AbortToken);

        // then: empty list and failure recorded in DiscoveryState
        first.Should().BeEmpty();
        directory.DiscoveryState.Should().Be("Service discovery did not answer (InvalidOperationException).");

        // when: cache expires and discovery answers
        _time.Advance(PeerDirectory.DiscoveryLifetime + TimeSpan.FromSeconds(1));
        var recovered = await directory.GetPeersAsync(AbortToken);

        // then: nodes are found
        recovered.Should().ContainSingle().Which.Name.Should().Be("node-b");
        directory.DiscoveryState.Should().Be("Service discovery lists 1 node(s).");
    }

    [Fact]
    public async Task should_let_second_caller_read_peers_when_cold_start_refresh_caller_is_cancelled()
    {
        // given: cold start where the first discovery read pauses on a barrier and the second read succeeds immediately
        var provider = new ColdBarrierDiscovery(
            [ForwardingHost.Entry("node-b", "https://node-b")],
            pauseOnlyFirstCall: true
        );
        await using var nodeA = await ForwardingHost.StartAsync(
            "node-a",
            _network,
            _discoveryA,
            _time,
            _logA,
            AbortToken,
            configure: services => services.AddSingleton<INodeDiscoveryProvider>(provider)
        );
        var directory = nodeA.Services.GetRequiredService<PeerDirectory>();
        using var firstCancellation = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);

        var firstTask = directory.GetPeersAsync(firstCancellation.Token);
        await provider.Entered;
        var secondTask = directory.GetPeersAsync(AbortToken);
        secondTask.IsCompleted.Should().BeFalse();

        // when: the first caller cancels while the second is waiting on the cold start
        await firstCancellation.CancelAsync();
        var waitFirst = async () => await firstTask;

        // then: the first caller observes cancellation and the second caller reads and receives the nodes
        await waitFirst.Should().ThrowAsync<OperationCanceledException>();
        var second = await secondTask;
        second.Should().ContainSingle().Which.Name.Should().Be("node-b");
        provider.Calls.Should().Be(2);
    }

    private sealed class FailFirstReadDiscovery(IReadOnlyList<DashboardNode> recovered) : INodeDiscoveryProvider
    {
        private int _calls;

        public Task<IList<DashboardNode>> GetNodesAsync(
            string? ns = null,
            CancellationToken cancellationToken = default
        )
        {
            if (Interlocked.Increment(ref _calls) == 1)
            {
                throw new InvalidOperationException("Discovery backend unavailable.");
            }

            return Task.FromResult<IList<DashboardNode>>([.. recovered]);
        }

        public Task<DashboardNode?> GetNodeAsync(
            string nodeName,
            string? ns = null,
            CancellationToken cancellationToken = default
        ) => Task.FromResult<DashboardNode?>(null);
    }

    private sealed class ColdBarrierDiscovery(IReadOnlyList<DashboardNode> result, bool pauseOnlyFirstCall = false)
        : INodeDiscoveryProvider
    {
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _calls;

        public Task Entered => _entered.Task;

        public int Calls => Volatile.Read(ref _calls);

        public void Release() => _release.TrySetResult();

        public async Task<IList<DashboardNode>> GetNodesAsync(
            string? ns = null,
            CancellationToken cancellationToken = default
        )
        {
            var call = Interlocked.Increment(ref _calls);
            if (call == 1 || !pauseOnlyFirstCall)
            {
                _entered.TrySetResult();
                await _release.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }

            return [.. result];
        }

        public Task<DashboardNode?> GetNodeAsync(
            string nodeName,
            string? ns = null,
            CancellationToken cancellationToken = default
        ) => Task.FromResult<DashboardNode?>(null);
    }

    private sealed class HangingSecondReadDiscovery(IReadOnlyList<DashboardNode> first) : INodeDiscoveryProvider
    {
        private int _calls;

        public Task<IList<DashboardNode>> GetNodesAsync(
            string? ns = null,
            CancellationToken cancellationToken = default
        )
        {
            if (Interlocked.Increment(ref _calls) == 1)
            {
                return Task.FromResult<IList<DashboardNode>>([.. first]);
            }

            return HangingReads.NeverAnswerAsync<IList<DashboardNode>>(cancellationToken);
        }

        public Task<DashboardNode?> GetNodeAsync(
            string nodeName,
            string? ns = null,
            CancellationToken cancellationToken = default
        ) => Task.FromResult<DashboardNode?>(null);
    }

    private sealed class BarrierDiscovery(IReadOnlyList<DashboardNode> first, IReadOnlyList<DashboardNode> second)
        : INodeDiscoveryProvider
    {
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _calls;

        public Task SecondReadEntered => _entered.Task;

        public void ReleaseSecondRead() => _release.TrySetResult();

        public async Task<IList<DashboardNode>> GetNodesAsync(
            string? ns = null,
            CancellationToken cancellationToken = default
        )
        {
            if (Interlocked.Increment(ref _calls) == 1)
            {
                return [.. first];
            }

            _entered.TrySetResult();
            await _release.Task.WaitAsync(cancellationToken).ConfigureAwait(false);

            return [.. second];
        }

        public Task<DashboardNode?> GetNodeAsync(
            string nodeName,
            string? ns = null,
            CancellationToken cancellationToken = default
        ) => Task.FromResult<DashboardNode?>(null);
    }

    private sealed class PathBaseStartupFilter(string pathBase, Action<string> onPathBase) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) =>
            app =>
            {
                app.UsePathBase(pathBase);
                app.Use(
                    (context, nextMiddleware) =>
                    {
                        onPathBase(context.Request.PathBase.Value ?? string.Empty);
                        return nextMiddleware(context);
                    }
                );
                next(app);
            };
    }

    private async Task<WebApplication> _StartBAsync(Action<DashboardForwardingOptions>? options = null)
    {
        var app = await ForwardingHost.StartAsync("node-b", _network, _discoveryB, _time, _logB, AbortToken, options);
        _network.Add("node-b", app);

        return app;
    }

    private Task<WebApplication> _StartAAsync() =>
        ForwardingHost.StartAsync("node-a", _network, _discoveryA, _time, _logA, AbortToken);

    private int _AttentionCalls(string? host = null) =>
        _network.Calls.Count(call =>
            call.Uri.AbsolutePath.EndsWith("/peer/attention", StringComparison.Ordinal)
            && (host is null || string.Equals(call.Uri.Host, host, StringComparison.Ordinal))
        );

    private async Task<List<(string Id, string Title)>> _NeedsYouAsync(HttpClient client, string cookie)
    {
        var messaging = await _NeedsYouModuleAsync(client, cookie);

        return
        [
            .. messaging
                .GetProperty("items")
                .EnumerateArray()
                .Select(item => (item.GetProperty("id").GetString()!, item.GetProperty("title").GetString()!)),
        ];
    }

    private async Task<JsonElement> _NeedsYouModuleAsync(HttpClient client, string cookie)
    {
        using var response = await MessagingCommandHost.GetAsync(client, "/headless/api/needs-you", cookie, AbortToken);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var modules = (await MessagingCommandHost.ReadAsync(response, AbortToken)).GetProperty("modules");

        return modules
            .EnumerateArray()
            .Single(module =>
                string.Equals(
                    module.GetProperty("id").GetString(),
                    MessagingDashboardOptions.ModuleId,
                    StringComparison.Ordinal
                )
            )
            .Clone();
    }

    private async Task<string?> _DetailAsync(HttpResponseMessage response) =>
        (await MessagingCommandHost.ReadAsync(response, AbortToken)).GetProperty("detail").GetString();

    private async Task<long> _ReceivedCountAsync(IDataStorage storage) =>
        (
            await storage
                .GetMonitoringApi()
                .CountMessagesAsync(new MessageListQuery { MessageType = MessageType.Subscribe }, 100, AbortToken)
        ).Count;
}
