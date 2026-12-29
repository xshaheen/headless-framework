// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using System.Text;
using Headless.Dashboard;
using Headless.Messaging.Dashboard;
using Headless.Messaging.Persistence;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Tests.Module;

namespace Tests.Forwarding;

/// <summary>
/// Key mode admits a forwarded call by its signature: what a node signs, what a peer refuses, and the round trip through
/// the real signing handler and the forwarding scheme.
/// </summary>
public sealed class ForwardingSignatureTests : TestBase
{
    private const string _Api = "/headless/api/messaging";
    private const string _Scope = _Api + "/peer/operations/messaging.re-execute/scope";
    private const string _Chunk = _Api + "/peer/operations/messaging.re-execute/chunk";
    private const string _ChunkBody = """{"token":"not-a-token","reason":"incident 42"}""";

    private static readonly string _NewKey = new('n', DashboardForwardingOptions.MinimumKeyLength);
    private static readonly string _WrongKey = new('w', DashboardForwardingOptions.MinimumKeyLength);

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 11, 8, 12, 0, 0, TimeSpan.Zero));
    private readonly PeerNetwork _network = new();
    private readonly StaticDiscovery _discoveryA = new();
    private readonly StaticDiscovery _discoveryB = new();
    private readonly RecordingOperatorLog _logA = new();
    private readonly RecordingOperatorLog _logB = new();

    public ForwardingSignatureTests()
    {
        _discoveryA.Set(ForwardingHost.Entry("node-b", "https://node-b"));
    }

    [Fact]
    public async Task should_refuse_a_call_captured_for_another_node_with_401_wrong_node_without_reading_the_store()
    {
        // given: node A discovers a third address node-x alongside node B; node B holds a received row with a payload
        _discoveryA.Set(
            ForwardingHost.Entry("node-b", "https://node-b"),
            ForwardingHost.Entry("node-x", "https://node-x")
        );

        var storeReads = 0;
        IDataStorage? innerStorageB = null;
        await using var nodeB = await ForwardingHost.StartAsync(
            "node-b",
            _network,
            _discoveryB,
            _time,
            _logB,
            AbortToken,
            configure: services =>
            {
                var descriptor = services.Last(d => d.ServiceType == typeof(IDataStorage));
                services.Replace(
                    ServiceDescriptor.Singleton<IDataStorage>(sp =>
                    {
                        innerStorageB = (IDataStorage)(
                            descriptor.ImplementationInstance
                            ?? descriptor.ImplementationFactory?.Invoke(sp)
                            ?? ActivatorUtilities.CreateInstance(sp, descriptor.ImplementationType!)
                        );
                        var spy = Substitute.For<IDataStorage>();
                        spy.GetMonitoringApi()
                            .Returns(_ =>
                            {
                                Interlocked.Increment(ref storeReads);
                                return innerStorageB.GetMonitoringApi();
                            });

                        return spy;
                    })
                );
            }
        );
        _network.Add("node-b", nodeB);

        // Resolve IDataStorage once so innerStorageB is initialized, then seed node B's store directly.
        _ = nodeB.Services.GetRequiredService<IDataStorage>();
        var rowOnB = await MessagingCommandHost.InboxFailureAsync(
            innerStorageB!,
            "secret-order",
            """{"secret":"node-b-only"}""",
            AbortToken
        );

        await using var nodeA = await _StartAAsync();
        var captured = new List<HttpRequestMessage>();
        _network.Answer("node-x", request =>
        {
            captured.Add(_CloneRequest(request));

            return request.RequestUri!.AbsolutePath.EndsWith("/peer/payload", StringComparison.Ordinal)
                ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"items":[]}""", Encoding.UTF8, "application/json"),
                };
        });

        using var clientA = MessagingCommandHost.Client(nodeA);
        var cookieA = await MessagingCommandHost.SignInAsync(clientA, "ops", AbortToken);

        // Node A sends a signed GET read and a signed payload read to node-x.
        using var readOnA = await MessagingCommandHost.GetAsync(
            clientA,
            $"{_Api}/received?node=node-x",
            cookieA,
            AbortToken
        );
        readOnA.StatusCode.Should().Be(HttpStatusCode.OK);

        var payloadId = $"node-x~primary~{rowOnB.StorageId:D}";
        using var payloadOnA = await MessagingCommandHost.GetAsync(
            clientA,
            $"/headless/api/payload?module={MessagingDashboardOptions.ModuleId}&kind=received&id={Uri.EscapeDataString(payloadId)}",
            cookieA,
            AbortToken
        );

        captured.Should().HaveCount(2);
        captured[1]
            .Headers.GetValues(ForwardingProtocol.PayloadHeader)
            .Should()
            .Equal(ForwardingProtocol.PayloadAllowed);

        // when: rogue node-x replays both captured requests unchanged to node B
        using var clientB = MessagingCommandHost.Client(nodeB);
        using var replayedReadRequest = captured[0];
        using var replayedPayloadRequest = captured[1];
        using var replayedRead = await clientB.SendAsync(replayedReadRequest, AbortToken);
        using var replayedPayload = await clientB.SendAsync(replayedPayloadRequest, AbortToken);

        // then: node B refuses both as wrong-node and never reads its store
        replayedRead.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        replayedRead.Headers.GetValues(ForwardingProtocol.RefusalHeader).Should().Equal("wrong-node");
        replayedPayload.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        replayedPayload.Headers.GetValues(ForwardingProtocol.RefusalHeader).Should().Equal("wrong-node");
        Volatile.Read(ref storeReads).Should().Be(0);
    }

    [Fact]
    public async Task should_not_consume_a_nonce_slot_when_refusing_a_call_for_another_node()
    {
        // given: a capacity-1 nonce cache so recording the wrong-node call would block the follow-up call
        await using var nodeB = await ForwardingHost.StartAsync(
            "node-b",
            _network,
            _discoveryB,
            _time,
            _logB,
            AbortToken,
            configure: services =>
                services.Replace(ServiceDescriptor.Singleton(new ForwardingNonceCache(_time, capacity: 1)))
        );
        using var client = MessagingCommandHost.Client(nodeB);
        const string sharedNonce = "AAAAAAAAAAAAAAAAAAAAAA";
        var timestamp = _time.GetUtcNow().ToUnixTimeSeconds();

        using var wrongNodeCall = _Read();
        _SignWithFixedNonce(wrongNodeCall, "node-x", timestamp, sharedNonce);

        using var localNodeCall = _Read();
        _SignWithFixedNonce(localNodeCall, "node-b", timestamp, sharedNonce);

        // when: the wrong-node call arrives first, followed by a valid call for this node using the same nonce
        using var wrongNodeResponse = await client.SendAsync(wrongNodeCall, AbortToken);
        using var localNodeResponse = await client.SendAsync(localNodeCall, AbortToken);

        // then: the wrong-node call is refused without recording the nonce or taking the single cache slot
        wrongNodeResponse.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        wrongNodeResponse
            .Headers.GetValues(ForwardingProtocol.RefusalHeader)
            .Should()
            .Equal(ForwardingProtocol.RefusalWrongNode);
        localNodeResponse.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("empty")]
    [InlineData("too-long")]
    [InlineData("control")]
    [InlineData("wrong-case")]
    public async Task should_refuse_with_401_wrong_node_for_invalid_or_mismatched_target_node_headers(string kind)
    {
        // given
        await using var nodeB = await _StartBAsync();
        using var client = MessagingCommandHost.Client(nodeB);
        using var request = _Read();

        string? to = kind switch
        {
            "missing" => null,
            "empty" => null,
            "too-long" => new string('b', 257),
            "control" => "node-b\n",
            "wrong-case" => "NODE-B",
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };

        if (string.Equals(kind, "empty", StringComparison.Ordinal))
        {
            request.Headers.TryAddWithoutValidation(ForwardingProtocol.NodeHeader, string.Empty);
        }

        await ForwardingHost.SignAsync(request, _time, AbortToken, to: to);

        // when
        using var response = await client.SendAsync(request, AbortToken);

        // then
        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        response
            .Headers.GetValues(ForwardingProtocol.RefusalHeader)
            .Should()
            .Equal(ForwardingProtocol.RefusalWrongNode);
    }

    private static void _SignWithFixedNonce(HttpRequestMessage request, string to, long timestamp, string nonce)
    {
        var escapedTo = Uri.EscapeDataString(to);
        request.Headers.TryAddWithoutValidation(ForwardingProtocol.NodeHeader, escapedTo);
        var target = request.RequestUri!.IsAbsoluteUri
            ? request.RequestUri.PathAndQuery
            : new Uri(new Uri("http://localhost/"), request.RequestUri).PathAndQuery;
        var canonical = ForwardingSignature.Canonical(
            timestamp,
            nonce,
            request.Method.Method,
            target,
            ForwardingSignature.EmptyBodyHash,
            request.Headers.GetValues(ForwardingProtocol.HopHeader).Single(),
            escapedTo,
            request.Headers.GetValues(ForwardingProtocol.ActorHeader).Single(),
            request.Headers.GetValues(ForwardingProtocol.AccessHeader).Single(),
            string.Empty
        );
        var sig = System.Buffers.Text.Base64Url.EncodeToString(
            ForwardingSignature.Compute(ForwardingHost.Key, canonical)
        );
        request.Headers.TryAddWithoutValidation(
            ForwardingProtocol.SignatureHeader,
            $"{ForwardingSignature.Version};ts={timestamp};nonce={nonce};sig={sig}"
        );
    }

    private static HttpRequestMessage _CloneRequest(HttpRequestMessage source)
    {
        var clone = new HttpRequestMessage(source.Method, new Uri(source.RequestUri!.PathAndQuery, UriKind.Relative));

        foreach (var header in source.Headers)
        {
            clone.Headers.TryAddWithoutValidation(header.Key, header.Value);
        }

        return clone;
    }

    [Fact]
    public async Task should_report_wrong_node_with_operator_sentence_when_peer_knows_itself_under_another_name()
    {
        // given: discovery lists node B under alias-b while node B knows itself as node-b
        _discoveryA.Set(ForwardingHost.Entry("alias-b", "https://node-b"));
        await using var nodeB = await _StartBAsync();
        await using var nodeA = await _StartAAsync();
        using var client = MessagingCommandHost.Client(nodeA);
        var cookie = await MessagingCommandHost.SignInAsync(client, "ops", AbortToken);

        // when
        using var response = await MessagingCommandHost.GetAsync(
            client,
            $"{_Api}/received?node=alias-b",
            cookie,
            AbortToken
        );

        // then
        response.StatusCode.Should().Be(HttpStatusCode.BadGateway);
        response.Headers.GetValues(ForwardingProtocol.NodeStateHeader).Should().Equal(PeerState.WrongNode.ToWire());
        var body = await response.Content.ReadAsStringAsync(AbortToken);
        body.Should().Contain("Node alias-b knows itself under another name: give it the name service discovery lists");
        nodeA.Services.GetRequiredService<PeerDirectory>().StatusOf("alias-b")!.State.Should().Be(PeerState.WrongNode);
    }

    [Fact]
    public async Task should_admit_a_peer_whose_current_node_identity_becomes_known_after_directory_construction()
    {
        // given: node B's CurrentNodeIdentity is null when PeerDirectory is built, then becomes coord-b
        string? dynamicName = null;
        _discoveryA.Set(ForwardingHost.Entry("coord-b", "https://coord-b"));
        await using var nodeB = await ForwardingHost.StartAsync(
            "local-messaging-name",
            _network,
            _discoveryB,
            _time,
            _logB,
            AbortToken,
            configure: services => services.AddSingleton(new CurrentNodeIdentity(() => dynamicName))
        );
        _network.Add("coord-b", nodeB);

        // Resolve PeerDirectory while dynamicName is still null, as happens before membership registers.
        var directoryB = nodeB.Services.GetRequiredService<PeerDirectory>();
        directoryB.IsLocal("coord-b").Should().BeFalse();

        dynamicName = "coord-b";

        await using var nodeA = await _StartAAsync();
        using var client = MessagingCommandHost.Client(nodeA);
        var cookie = await MessagingCommandHost.SignInAsync(client, "ops", AbortToken);

        // when
        using var response = await MessagingCommandHost.GetAsync(
            client,
            $"{_Api}/received?node=coord-b",
            cookie,
            AbortToken
        );

        // then
        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task should_admit_a_signed_read_when_the_signature_matches_the_key()
    {
        // given
        await using var nodeB = await _StartBAsync();
        using var client = MessagingCommandHost.Client(nodeB);
        using var request = _Read();
        await ForwardingHost.SignAsync(request, _time, AbortToken);

        // when
        using var response = await client.SendAsync(request, AbortToken);

        // then
        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task should_admit_a_signed_call_and_hand_the_endpoint_its_whole_body_when_the_call_has_a_body()
    {
        // given
        await using var nodeB = await _StartBAsync(_Operate);
        using var client = MessagingCommandHost.Client(nodeB);
        using var request = _Write(_Chunk, _ChunkBody);
        await ForwardingHost.SignAsync(request, _time, AbortToken);

        // when
        using var response = await client.SendAsync(request, AbortToken);

        // then: the endpoint parsed the body the signature check had already hashed, and refused only its token
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var problem = await MessagingCommandHost.ReadAsync(response, AbortToken);
        problem.GetProperty("rules").GetProperty("token").GetString().Should().Be("invalid");
    }

    [Fact]
    public async Task should_admit_a_call_signed_with_either_key_when_the_previous_key_is_set()
    {
        // given
        await using var nodeB = await _StartBAsync(options =>
        {
            options.Key = _NewKey;
            options.PreviousKey = ForwardingHost.Key;
        });
        using var client = MessagingCommandHost.Client(nodeB);
        using var signedWithPrevious = _Read();
        await ForwardingHost.SignAsync(signedWithPrevious, _time, AbortToken, ForwardingHost.Key);
        using var signedWithCurrent = _Read();
        await ForwardingHost.SignAsync(signedWithCurrent, _time, AbortToken, _NewKey);

        // when
        using var previous = await client.SendAsync(signedWithPrevious, AbortToken);
        using var current = await client.SendAsync(signedWithCurrent, AbortToken);

        // then
        previous.StatusCode.Should().Be(HttpStatusCode.OK);
        current.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task should_refuse_a_signed_peer_content_scope_that_carries_no_payload_permission()
    {
        // given: node A's operator may operate, but node A did not send the payload permission
        await using var nodeB = await _StartBAsync(_Operate);
        using var client = MessagingCommandHost.Client(nodeB);
        using var request = _Write(_Scope, """{"filter":{"status":"Failed","content":"national-id"}}""");
        await ForwardingHost.SignAsync(request, _time, AbortToken);

        // when
        using var response = await client.SendAsync(request, AbortToken);

        // then
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var problem = await response.Content.ReadAsStringAsync(AbortToken);
        problem.Should().Contain("Needs payload permission").And.NotContain("national-id");
    }

    [Theory]
    [InlineData(false, HttpStatusCode.Forbidden)]
    [InlineData(true, HttpStatusCode.NotFound)]
    public async Task should_serve_a_peer_payload_read_only_when_the_signed_call_carries_the_payload_permission(
        bool payload,
        HttpStatusCode expected
    )
    {
        // given: a payload read for a row node B does not hold, so a call past the permission check finds nothing
        await using var nodeB = await _StartBAsync();
        using var client = MessagingCommandHost.Client(nodeB);
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            new Uri(
                _Api + "/peer/payload?kind=published&id=node-b~primary~0192f3c1-7a1b-7c3d-9e4f-0a1b2c3d4e5f",
                UriKind.Relative
            )
        );
        _AddForwardedHeaders(request, ForwardingProtocol.AccessView);

        if (payload)
        {
            request.Headers.TryAddWithoutValidation(
                ForwardingProtocol.PayloadHeader,
                ForwardingProtocol.PayloadAllowed
            );
        }

        await ForwardingHost.SignAsync(request, _time, AbortToken);

        // when
        using var response = await client.SendAsync(request, AbortToken);

        // then
        response.StatusCode.Should().Be(expected);
    }

    [Theory]
    [InlineData("body")]
    [InlineData("path")]
    [InlineData("query")]
    [InlineData("actor")]
    [InlineData("access")]
    [InlineData("hop")]
    [InlineData("node")]
    [InlineData("payload")]
    public async Task should_refuse_with_401_key_rejected_when_a_signed_part_of_the_call_changed_after_signing(
        string tampered
    )
    {
        // given
        await using var nodeB = await _StartBAsync(_Operate);
        using var client = MessagingCommandHost.Client(nodeB);
        using var request = _Write(_Scope, "not json");
        await ForwardingHost.SignAsync(request, _time, AbortToken);
        _Tamper(request, tampered);

        // when
        using var response = await client.SendAsync(request, AbortToken);

        // then
        await _ShouldBeRejectedAsync(response, request);
    }

    [Theory]
    [InlineData(-61)]
    [InlineData(61)]
    [InlineData(-3600)]
    public async Task should_refuse_with_401_key_rejected_when_the_timestamp_is_outside_the_clock_skew(int seconds)
    {
        // given
        await using var nodeB = await _StartBAsync();
        using var client = MessagingCommandHost.Client(nodeB);
        using var request = _Read();
        await ForwardingHost.SignAsync(
            request,
            new FakeTimeProvider(_time.GetUtcNow().AddSeconds(seconds)),
            AbortToken
        );

        // when
        using var response = await client.SendAsync(request, AbortToken);

        // then
        await _ShouldBeRejectedAsync(response, request);
    }

    [Theory]
    [InlineData(-60)]
    [InlineData(60)]
    public async Task should_admit_a_signed_call_when_its_clock_is_off_by_at_most_the_clock_skew(int seconds)
    {
        // given
        await using var nodeB = await _StartBAsync();
        using var client = MessagingCommandHost.Client(nodeB);
        using var request = _Read();
        await ForwardingHost.SignAsync(
            request,
            new FakeTimeProvider(_time.GetUtcNow().AddSeconds(seconds)),
            AbortToken
        );

        // when
        using var response = await client.SendAsync(request, AbortToken);

        // then
        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task should_refuse_a_replay_with_401_key_rejected_when_the_same_signed_call_arrives_twice()
    {
        // given
        await using var nodeB = await _StartBAsync();
        using var client = MessagingCommandHost.Client(nodeB);
        using var first = _Read();
        await ForwardingHost.SignAsync(first, _time, AbortToken);
        using var replay = _Read();
        replay.Headers.TryAddWithoutValidation(
            ForwardingProtocol.NodeHeader,
            first.Headers.GetValues(ForwardingProtocol.NodeHeader)
        );
        replay.Headers.TryAddWithoutValidation(
            ForwardingProtocol.SignatureHeader,
            first.Headers.GetValues(ForwardingProtocol.SignatureHeader)
        );

        // when
        using var admitted = await client.SendAsync(first, AbortToken);
        using var replayed = await client.SendAsync(replay, AbortToken);

        // then
        admitted.StatusCode.Should().Be(HttpStatusCode.OK);
        await _ShouldBeRejectedAsync(replayed, replay);
    }

    [Fact]
    public async Task should_refuse_with_401_key_rejected_when_the_call_is_signed_with_another_key()
    {
        // given
        await using var nodeB = await _StartBAsync();
        using var client = MessagingCommandHost.Client(nodeB);
        using var request = _Read();
        await ForwardingHost.SignAsync(request, _time, AbortToken, _WrongKey);

        // when
        using var response = await client.SendAsync(request, AbortToken);

        // then
        await _ShouldBeRejectedAsync(response, request);
    }

    [Theory]
    [InlineData("")]
    [InlineData("v2")]
    [InlineData("v2;ts=1;nonce=AAAAAAAAAAAAAAAAAAAAAA;sig=short")]
    [InlineData("v1;ts=1;nonce=AAAAAAAAAAAAAAAAAAAAAA;sig=AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    [InlineData("v3;ts=1;nonce=AAAAAAAAAAAAAAAAAAAAAA;sig=AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    public async Task should_refuse_with_401_key_rejected_when_the_signature_is_missing_or_malformed(string header)
    {
        // given
        await using var nodeB = await _StartBAsync();
        using var client = MessagingCommandHost.Client(nodeB);
        using var request = _Read();

        if (header.Length > 0)
        {
            request.Headers.TryAddWithoutValidation(ForwardingProtocol.SignatureHeader, header);
        }

        // when
        using var response = await client.SendAsync(request, AbortToken);

        // then
        await _ShouldBeRejectedAsync(response, request);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_refuse_with_401_key_rejected_when_the_call_carries_the_raw_key_header_of_older_builds(
        bool alsoSigned
    )
    {
        // given
        await using var nodeB = await _StartBAsync();
        using var client = MessagingCommandHost.Client(nodeB);
        using var request = _Read();
        request.Headers.TryAddWithoutValidation(ForwardingProtocol.LegacyKeyHeader, ForwardingHost.Key);

        if (alsoSigned)
        {
            await ForwardingHost.SignAsync(request, _time, AbortToken);
        }

        // when
        using var response = await client.SendAsync(request, AbortToken);

        // then
        await _ShouldBeRejectedAsync(response, request);
    }

    [Fact]
    public async Task should_admit_a_forwarded_read_and_send_no_key_when_a_node_calls_its_peer_through_the_client()
    {
        // given
        await using var nodeB = await _StartBAsync();
        await using var nodeA = await _StartAAsync();
        var sent = new List<string>();
        _network.Answer("node-b", request =>
        {
            lock (sent)
            {
                sent.AddRange(request.Headers.SelectMany(static header => header.Value));
            }

            return null;
        });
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
        var call = _network.Calls.Should().ContainSingle().Subject;
        call.Signed.Should().BeTrue();
        call.CarriedRawKey.Should().BeFalse();

        lock (sent)
        {
            sent.Should().NotBeEmpty().And.NotContain(value => value.Contains(ForwardingHost.Key));
        }
    }

    // Each row is one moment of the three-roll rotation, with node A rolled ahead of node B and then behind it.
    [Theory]
    [InlineData("old", "new", "old", "-")] // first roll: A admits the new key, B not yet
    [InlineData("old", "-", "old", "new")]
    [InlineData("new", "old", "old", "new")] // second roll: A signs with the new key, B still with the old
    [InlineData("old", "new", "new", "old")]
    [InlineData("new", "-", "new", "old")] // third roll: A dropped the old key, B not yet
    [InlineData("new", "old", "new", "-")]
    public async Task should_keep_forwarding_during_a_rotation_when_the_nodes_are_rolled_one_at_a_time(
        string keyA,
        string previousKeyA,
        string keyB,
        string previousKeyB
    )
    {
        // given
        await using var nodeB = await _StartBAsync(options =>
        {
            options.Key = _KeyNamed(keyB);
            options.PreviousKey = _KeyNamed(previousKeyB);
        });
        await using var nodeA = await _StartAAsync(options =>
        {
            options.Key = _KeyNamed(keyA);
            options.PreviousKey = _KeyNamed(previousKeyA);
        });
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
    }

    [Fact]
    public async Task should_show_node_b_as_key_rejected_when_node_a_signs_with_a_key_node_b_does_not_hold()
    {
        // given: node B finished the rotation and dropped the previous key, node A still signs with it
        await using var nodeB = await _StartBAsync(options => options.Key = _NewKey);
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

        // then
        response.StatusCode.Should().Be(HttpStatusCode.BadGateway);
        response.Headers.GetValues(ForwardingProtocol.NodeStateHeader).Should().Equal(PeerState.KeyRejected.ToWire());
    }

    [Fact]
    public async Task should_round_sub_second_max_clock_skew_up_to_whole_seconds()
    {
        // given: 500 ms skew rounds up to 1 whole second so crossing a Unix-second boundary is admitted
        var serverClock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 8, 12, 0, 1, 100, TimeSpan.Zero));
        await using var nodeB = await ForwardingHost.StartAsync(
            "node-b",
            _network,
            _discoveryB,
            serverClock,
            _logB,
            AbortToken,
            options => options.MaxClockSkew = TimeSpan.FromMilliseconds(500)
        );
        using var client = MessagingCommandHost.Client(nodeB);
        using var withinRoundedSkew = _Read();
        await ForwardingHost.SignAsync(
            withinRoundedSkew,
            new FakeTimeProvider(new DateTimeOffset(2026, 11, 8, 12, 0, 0, 900, TimeSpan.Zero)),
            AbortToken
        );
        using var outsideRoundedSkew = _Read();
        await ForwardingHost.SignAsync(
            outsideRoundedSkew,
            new FakeTimeProvider(new DateTimeOffset(2026, 11, 8, 11, 59, 59, 900, TimeSpan.Zero)),
            AbortToken
        );

        // when
        using var admitted = await client.SendAsync(withinRoundedSkew, AbortToken);
        using var refused = await client.SendAsync(outsideRoundedSkew, AbortToken);

        // then
        admitted.StatusCode.Should().Be(HttpStatusCode.OK);
        await _ShouldBeRejectedAsync(refused, outsideRoundedSkew);
    }

    [Theory]
    [InlineData("long")]
    [InlineData("spaces")]
    [InlineData("non-ascii")]
    [InlineData("percent")]
    [InlineData("plus")]
    [InlineData("max-actor-and-hop")]
    [InlineData("surrogate-cut")]
    public async Task should_admit_escaped_hop_names_up_to_256_chars_with_spaces_and_non_ascii(string kind)
    {
        // given
        var (actor, hopName, expectedActor) = kind switch
        {
            "long" => ("ops", new string('a', 256), "ops via " + new string('a', 191) + "…"),
            "spaces" => ("ops", "eu west node 1", "ops via eu west node 1"),
            "non-ascii" => ("ops", "nöde-東京-م", "ops via nöde-東京-م"),
            "percent" => ("ops", "node%1", "ops via node%1"),
            "plus" => ("ops", "node+1", "ops via node+1"),
            "max-actor-and-hop" => (
                new string('u', 128),
                new string('n', 256),
                new string('u', 128) + " via " + new string('n', 66) + "…"
            ),
            _ => (
                "ops",
                new string('a', 190) + "\U0001F680" + new string('b', 10),
                "ops via " + new string('a', 190) + "…"
            ),
        };
        string? admittedFromClaim = null;
        await using var nodeB = await ForwardingHost.StartAsync(
            "node-b",
            _network,
            _discoveryB,
            _time,
            _logB,
            AbortToken,
            _Operate,
            configure: services =>
                services.AddSingleton<IStartupFilter>(
                    new RequestMiddlewareFilter(
                        async (context, next) =>
                        {
                            await next(context);
                            admittedFromClaim = context.User.FindFirst(ForwardingProtocol.FromClaim)?.Value;
                        }
                    )
                )
        );
        var storageB = nodeB.Services.GetRequiredService<Headless.Messaging.Persistence.IDataStorage>();
        var row = await MessagingCommandHost.InboxFailureAsync(storageB, "order-1", AbortToken);
        using var client = MessagingCommandHost.Client(nodeB);
        var id = $"node-b~primary~{row.StorageId:D}";
        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            new Uri($"{_Api}/commands/{MessagingCommands.ReExecuteId}", UriKind.Relative)
        )
        {
            Content = new StringContent(
                $$"""{"ids":["{{id}}"],"reason":"retry","confirmed":true}""",
                Encoding.UTF8,
                "application/json"
            ),
        };
        request.Headers.TryAddWithoutValidation(ForwardingProtocol.HopHeader, Uri.EscapeDataString(hopName));
        request.Headers.TryAddWithoutValidation(ForwardingProtocol.ActorHeader, Uri.EscapeDataString(actor));
        request.Headers.TryAddWithoutValidation(ForwardingProtocol.AccessHeader, ForwardingProtocol.AccessOperate);
        request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
        await ForwardingHost.SignAsync(request, _time, AbortToken);

        // when
        using var response = await client.SendAsync(request, AbortToken);

        // then
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var payload = await MessagingCommandHost.ReadAsync(response, AbortToken);
        payload.GetProperty("rows")[0].GetProperty("outcome").GetString().Should().Be("done");
        var entry = _logB.Entries.Should().ContainSingle().Subject;
        entry.Done.Should().Be(1);
        entry.Failed.Should().Be(0);
        entry.Actor.Should().Be(expectedActor);
        entry.Actor.Length.Should().BeLessThanOrEqualTo(200);
        entry.Actor.Any(char.IsSurrogate).Should().BeFalse();
        admittedFromClaim.Should().Be(hopName);
    }

    [Fact]
    public async Task should_escape_long_non_ascii_node_name_in_forwarding_client_and_admit_on_peer()
    {
        // given
        var callerNode = new string('a', 60) + "-nöde-α";
        string? wireHop = null;
        await using var nodeB = await _StartBAsync();
        await using var nodeA = await ForwardingHost.StartAsync(
            callerNode,
            _network,
            _discoveryA,
            _time,
            _logA,
            AbortToken
        );
        _network.Answer("node-b", request =>
        {
            wireHop = request.Headers.GetValues(ForwardingProtocol.HopHeader).Single();
            return null;
        });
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
        wireHop.Should().Be(Uri.EscapeDataString(callerNode));
    }

    [Theory]
    [InlineData("too-long")]
    [InlineData("lf")]
    [InlineData("cr")]
    [InlineData("nul")]
    [InlineData("tab")]
    [InlineData("line-separator")]
    [InlineData("whitespace-only")]
    public async Task should_refuse_hop_names_over_256_characters_or_containing_control_characters(string kind)
    {
        // given
        var rawHop = kind switch
        {
            "too-long" => new string('n', 257),
            "lf" => Uri.EscapeDataString("node\na"),
            "cr" => Uri.EscapeDataString("node\ra"),
            "nul" => Uri.EscapeDataString("node\0a"),
            "tab" => Uri.EscapeDataString("node\ta"),
            "line-separator" => Uri.EscapeDataString("node\u2028a"),
            _ => Uri.EscapeDataString("   "),
        };
        await using var nodeB = await _StartBAsync();
        using var client = MessagingCommandHost.Client(nodeB);
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(_Api + "/received", UriKind.Relative));
        request.Headers.TryAddWithoutValidation(ForwardingProtocol.HopHeader, rawHop);
        request.Headers.TryAddWithoutValidation(ForwardingProtocol.ActorHeader, "ops");
        request.Headers.TryAddWithoutValidation(ForwardingProtocol.AccessHeader, ForwardingProtocol.AccessView);
        request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
        await ForwardingHost.SignAsync(request, _time, AbortToken);

        // when
        using var response = await client.SendAsync(request, AbortToken);

        // then
        await _ShouldBeRejectedAsync(response, request);
    }

    [Fact]
    public async Task should_answer_413_without_refusal_header_when_signed_body_exceeds_default_limit_without_server_limit()
    {
        // given: TestServer sets no MaxRequestBodySize, and MaxResponseBytes is raised above 30,000,000 bytes
        await using var nodeB = await _StartBAsync(options =>
        {
            options.ForwardedAccess = DashboardForwardedAccess.Operate;
            options.MaxResponseBytes = 40_000_000;
        });
        using var client = MessagingCommandHost.Client(nodeB);
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(_Chunk, UriKind.Relative));
        _AddForwardedHeaders(request, ForwardingProtocol.AccessOperate);
        await ForwardingHost.SignAsync(request, _time, AbortToken);
        request.Content = new DeclaredLengthContent(30_000_001);

        // when
        using var response = await client.SendAsync(request, AbortToken);

        // then
        response.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
        response.Headers.Contains(ForwardingProtocol.RefusalHeader).Should().BeFalse();
    }

    [Fact]
    public async Task should_accept_signed_body_larger_than_max_response_bytes_when_below_server_limit()
    {
        // given: MaxResponseBytes (256) is smaller than the body (512), while the server allows 1,024 bytes
        await using var nodeB = await ForwardingHost.StartAsync(
            "node-b",
            _network,
            _discoveryB,
            _time,
            _logB,
            AbortToken,
            options =>
            {
                options.ForwardedAccess = DashboardForwardedAccess.Operate;
                options.MaxResponseBytes = 256;
            },
            configure: services =>
                services.AddSingleton<IStartupFilter>(
                    new RequestMiddlewareFilter(
                        static (context, next) =>
                        {
                            context.Features.Set<IHttpMaxRequestBodySizeFeature>(new FixedBodySizeFeature(1_024));
                            return next(context);
                        }
                    )
                )
        );
        using var client = MessagingCommandHost.Client(nodeB);
        using var request = _Write(_Chunk, _ChunkJsonOfExactBytes(512));
        await ForwardingHost.SignAsync(request, _time, AbortToken);

        // when
        using var response = await client.SendAsync(request, AbortToken);

        // then: the request reached the endpoint and its body was parsed as valid JSON with an invalid token
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var problem = await MessagingCommandHost.ReadAsync(response, AbortToken);
        problem.GetProperty("rules").GetProperty("token").GetString().Should().Be("invalid");
    }

    [Fact]
    public async Task should_keep_peer_answering_when_forwarded_body_exceeds_peer_limit()
    {
        // given
        await using var nodeB = await ForwardingHost.StartAsync(
            "node-b",
            _network,
            _discoveryB,
            _time,
            _logB,
            AbortToken,
            _Operate,
            configure: services =>
                services.AddSingleton<IStartupFilter>(
                    new RequestMiddlewareFilter(
                        static (context, next) =>
                        {
                            context.Features.Set<IHttpMaxRequestBodySizeFeature>(new FixedBodySizeFeature(256));
                            return next(context);
                        }
                    )
                )
        );
        _network.Add("node-b", nodeB);
        await using var nodeA = await _StartAAsync();
        var forwardingClient = nodeA.Services.GetRequiredService<ForwardingClient>();
        var directory = nodeA.Services.GetRequiredService<PeerDirectory>();
        var peer = (await directory.GetPeersAsync(AbortToken)).Single();
        var user = new System.Security.Claims.ClaimsPrincipal(
            new System.Security.Claims.ClaimsIdentity([new(System.Security.Claims.ClaimTypes.Name, "ops")], "test")
        );

        // when
        var result = await forwardingClient.SendAsync(
            peer,
            MessagingDashboardOptions.ModuleId,
            "node-a",
            HttpMethod.Post,
            "/peer/operations/messaging.re-execute/chunk",
            user,
            operate: true,
            payload: false,
            Encoding.UTF8.GetBytes(new string('x', 300)),
            AbortToken
        );

        // then: 413 is not treated as key-rejected
        result.Status.Should().Be(StatusCodes.Status413PayloadTooLarge);
        result.State.Should().Be(PeerState.Answering);
        var status = directory.StatusOf("node-b");
        status.Should().NotBeNull();
        status.State.Should().Be(PeerState.Answering);
    }

    [Fact]
    public async Task should_answer_413_without_refusal_header_when_server_max_request_body_size_is_exceeded()
    {
        // given: server cap is 256 bytes
        await using var nodeB = await ForwardingHost.StartAsync(
            "node-b",
            _network,
            _discoveryB,
            _time,
            _logB,
            AbortToken,
            _Operate,
            configure: services =>
                services.AddSingleton<IStartupFilter>(
                    new RequestMiddlewareFilter(
                        static (context, next) =>
                        {
                            context.Features.Set<IHttpMaxRequestBodySizeFeature>(new FixedBodySizeFeature(256));
                            return next(context);
                        }
                    )
                )
        );
        using var client = MessagingCommandHost.Client(nodeB);

        // Over limit with Content-Length
        var overLimitBytes = Encoding.UTF8.GetBytes(new string('x', 300));
        using var withLength = _Write(_Chunk, new string('x', 300));
        await ForwardingHost.SignAsync(withLength, _time, AbortToken);

        // Over limit without Content-Length (streaming)
        using var streaming = new HttpRequestMessage(HttpMethod.Post, new Uri(_Chunk, UriKind.Relative))
        {
            Content = new StreamingContent(overLimitBytes),
        };
        _AddForwardedHeaders(streaming, ForwardingProtocol.AccessOperate);
        await ForwardingHost.SignAsync(streaming, _time, AbortToken);
        // Re-create streaming content after SignAsync consumed it.
        streaming.Content = new StreamingContent(overLimitBytes);

        // Valid JSON of exact byte length 256 passes authentication and is read by the endpoint
        using var atLimit = _Write(_Chunk, _ChunkJsonOfExactBytes(256));
        await ForwardingHost.SignAsync(atLimit, _time, AbortToken);

        // when
        using var responseWithLength = await client.SendAsync(withLength, AbortToken);
        using var responseStreaming = await client.SendAsync(streaming, AbortToken);
        using var responseAtLimit = await client.SendAsync(atLimit, AbortToken);

        // then
        responseWithLength.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
        responseWithLength.Headers.Contains(ForwardingProtocol.RefusalHeader).Should().BeFalse();
        responseStreaming.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
        responseStreaming.Headers.Contains(ForwardingProtocol.RefusalHeader).Should().BeFalse();
        responseAtLimit.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var problem = await MessagingCommandHost.ReadAsync(responseAtLimit, AbortToken);
        problem.GetProperty("rules").GetProperty("token").GetString().Should().Be("invalid");
    }

    [Fact]
    public async Task should_answer_401_key_rejected_when_reading_the_body_fails_with_an_io_error()
    {
        // given
        await using var nodeB = await ForwardingHost.StartAsync(
            "node-b",
            _network,
            _discoveryB,
            _time,
            _logB,
            AbortToken,
            options => options.ForwardedAccess = DashboardForwardedAccess.Operate,
            configure: services =>
                services.AddSingleton<IStartupFilter>(
                    new RequestMiddlewareFilter(
                        static (context, next) =>
                        {
                            context.Request.Body = new FailingBodyStream();
                            return next(context);
                        }
                    )
                )
        );
        using var client = MessagingCommandHost.Client(nodeB);
        using var request = _Write(_Chunk, _ChunkBody);
        await ForwardingHost.SignAsync(request, _time, AbortToken);

        // when
        using var response = await client.SendAsync(request, AbortToken);

        // then
        await _ShouldBeRejectedAsync(response, request);
    }

    private static string _ChunkJsonOfExactBytes(int byteCount)
    {
        const string prefix = "{\"token\":\"not-a-token\",\"reason\":\"";
        const string suffix = "\"}";
        var json = prefix + new string('r', byteCount - prefix.Length - suffix.Length) + suffix;
        Encoding.UTF8.GetByteCount(json).Should().Be(byteCount);

        return json;
    }

    private sealed class DeclaredLengthContent(long declaredLength) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => Task.CompletedTask;

        protected override bool TryComputeLength(out long length)
        {
            length = declaredLength;
            return true;
        }
    }

    private sealed class StreamingContent(byte[] payload) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            stream.WriteAsync(payload, 0, payload.Length);

        protected override bool TryComputeLength(out long length)
        {
            length = -1;
            return false;
        }
    }

    private sealed class RequestMiddlewareFilter(Func<HttpContext, RequestDelegate, Task> middleware) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) =>
            app =>
            {
                app.Use(nextDelegate => context => middleware(context, nextDelegate));
                next(app);
            };
    }

    private sealed class FixedBodySizeFeature(long maxSize) : IHttpMaxRequestBodySizeFeature
    {
        public bool IsReadOnly => true;

        public long? MaxRequestBodySize
        {
            get => maxSize;
            set => throw new InvalidOperationException();
        }
    }

    private sealed class FailingBodyStream : Stream
    {
        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count) => throw new IOException("Connection reset.");

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.FromException<int>(new IOException("Connection reset."));

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static string? _KeyNamed(string name) =>
        name switch
        {
            "old" => ForwardingHost.Key,
            "new" => _NewKey,
            _ => null,
        };

    private static void _Operate(DashboardForwardingOptions options) =>
        options.ForwardedAccess = DashboardForwardedAccess.Operate;

    private static HttpRequestMessage _Read()
    {
        var request = new HttpRequestMessage(HttpMethod.Get, new Uri(_Api + "/received", UriKind.Relative));
        _AddForwardedHeaders(request, ForwardingProtocol.AccessView);

        return request;
    }

    private static HttpRequestMessage _Write(string path, string body)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, new Uri(path, UriKind.Relative))
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        _AddForwardedHeaders(request, ForwardingProtocol.AccessOperate);

        return request;
    }

    private static void _AddForwardedHeaders(HttpRequestMessage request, string access)
    {
        request.Headers.TryAddWithoutValidation(ForwardingProtocol.HopHeader, "node-a");
        request.Headers.TryAddWithoutValidation(ForwardingProtocol.ActorHeader, "ops");
        request.Headers.TryAddWithoutValidation(ForwardingProtocol.AccessHeader, access);
        request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
    }

    private static void _Tamper(HttpRequestMessage request, string part)
    {
        switch (part)
        {
            case "body":
                request.Content = new StringContent("not json!", Encoding.UTF8, "application/json");
                break;
            case "path":
                request.RequestUri = new Uri(request.RequestUri!, _Chunk);
                break;
            case "query":
                request.RequestUri = new Uri(request.RequestUri!, _Scope + "?x=1");
                break;
            case "actor":
                _Replace(request, ForwardingProtocol.ActorHeader, "admin");
                break;
            case "access":
                _Replace(request, ForwardingProtocol.AccessHeader, ForwardingProtocol.AccessView);
                break;
            case "hop":
                _Replace(request, ForwardingProtocol.HopHeader, "node-c");
                break;
            case "node":
                _Replace(request, ForwardingProtocol.NodeHeader, "node-c");
                break;
            case "payload":
                // The call was signed without the payload permission, so adding it afterwards breaks the signature.
                _Replace(request, ForwardingProtocol.PayloadHeader, ForwardingProtocol.PayloadAllowed);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(part), part, "Not a signed part of the call.");
        }
    }

    private static void _Replace(HttpRequestMessage request, string header, string value)
    {
        request.Headers.Remove(header);
        request.Headers.TryAddWithoutValidation(header, value);
    }

    private async Task _ShouldBeRejectedAsync(HttpResponseMessage response, HttpRequestMessage request)
    {
        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        response.Headers.GetValues(ForwardingProtocol.RefusalHeader).Should().Equal(ForwardingProtocol.RefusalKey);
        _logB.Entries.Should().BeEmpty();

        // The refusal never echoes a key or the signature the call sent.
        var body = await response.Content.ReadAsStringAsync(AbortToken);
        body.Should().NotContain(ForwardingHost.Key).And.NotContain(_NewKey);

        if (request.Headers.TryGetValues(ForwardingProtocol.SignatureHeader, out var signature))
        {
            var sent = signature.Single();

            if (sent.Length > 0)
            {
                body.Should().NotContain(sent);
            }
        }
    }

    private async Task<WebApplication> _StartBAsync(Action<DashboardForwardingOptions>? options = null)
    {
        var app = await ForwardingHost.StartAsync("node-b", _network, _discoveryB, _time, _logB, AbortToken, options);
        _network.Add("node-b", app);

        return app;
    }

    private Task<WebApplication> _StartAAsync(Action<DashboardForwardingOptions>? options = null) =>
        ForwardingHost.StartAsync("node-a", _network, _discoveryA, _time, _logA, AbortToken, options);
}
