// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using Headless.Dashboard;
using Headless.Messaging;
using Headless.Messaging.Dashboard;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Tests.Module;

namespace Tests.Forwarding;

/// <summary>
/// What a read relayed to another node may carry: the path stays inside the peer's Messaging API, a redirect is never
/// followed, the peer's answer is served as JSON, and an oversized answer is not read.
/// </summary>
public sealed class ForwardingRelayTests : TestBase
{
    private const string _Api = "/headless/api/messaging";
    private const string _PeerApi = _Api + "/";

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 11, 8, 12, 0, 0, TimeSpan.Zero));
    private readonly PeerNetwork _network = new();
    private readonly StaticDiscovery _discovery = new();
    private readonly RecordingOperatorLog _log = new();

    public ForwardingRelayTests()
    {
        _discovery.Set(ForwardingHost.Entry("node-b", "https://node-b"));
    }

    [Theory]
    [InlineData("ops", "/ops")]
    [InlineData("/ops:1", "/ops:1")]
    public async Task should_admit_forwarded_call_and_relay_read_when_base_path_has_no_leading_slash_or_contains_a_colon(
        string configuredBasePath,
        string normalizedBasePath
    )
    {
        // given: both nodes configure BasePath without a leading slash or with a colon in its first segment
        await using var nodeB = await ForwardingHost.StartAsync(
            "node-b",
            _network,
            _discovery,
            _time,
            _log,
            AbortToken,
            configureDashboard: dashboard => dashboard.SetBasePath(configuredBasePath)
        );
        _network.Add("node-b", nodeB);

        await using var nodeA = await ForwardingHost.StartAsync(
            "node-a",
            _network,
            _discovery,
            _time,
            _log,
            AbortToken,
            configureDashboard: dashboard => dashboard.SetBasePath(configuredBasePath)
        );

        // when: direct signed forwarded call to node-b
        using var peerClient = MessagingCommandHost.Client(nodeB);
        using var direct = new HttpRequestMessage(HttpMethod.Get, $"{normalizedBasePath}/api/messaging/received");
        direct.Headers.TryAddWithoutValidation(ForwardingProtocol.HopHeader, "node-a");
        direct.Headers.TryAddWithoutValidation(ForwardingProtocol.ActorHeader, "ops");
        direct.Headers.TryAddWithoutValidation(ForwardingProtocol.AccessHeader, ForwardingProtocol.AccessView);
        await ForwardingHost.SignAsync(direct, _time, AbortToken, to: "node-b");

        using var directResponse = await peerClient.SendAsync(direct, AbortToken);

        // then
        directResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        // when: relayed read through node-a to node-b
        using var client = MessagingCommandHost.Client(nodeA);
        var cookie = await MessagingCommandHost.SignInAsync(client, "ops", AbortToken, basePath: normalizedBasePath);
        using var relayed = await MessagingCommandHost.GetAsync(
            client,
            $"{normalizedBasePath}/api/messaging/received?node=node-b",
            cookie,
            AbortToken
        );

        // then
        relayed.StatusCode.Should().Be(HttpStatusCode.OK);
        var call = _network.Calls.Should().ContainSingle().Subject;
        call.Uri.AbsolutePath.Should().Be($"{normalizedBasePath}/api/messaging/received");
    }

    [Theory]
    [InlineData("a%5C..%5C..%5C..%5C..%5C..%5C..%5Cinternal%5Cmetrics")]
    [InlineData("a%5C..%5C..%5Cpeer%5Cattention")]
    [InlineData("id%3Fnode=node-c")]
    [InlineData("id%23fragment")]
    [InlineData("id%0Aline")]
    public async Task should_answer_400_and_call_no_node_when_a_relayed_path_segment_could_leave_the_api(string id)
    {
        // given
        await using var nodeA = await _StartAAsync();
        using var client = MessagingCommandHost.Client(nodeA);
        var cookie = await MessagingCommandHost.SignInAsync(client, "ops", AbortToken);

        // when
        using var response = await MessagingCommandHost.GetAsync(
            client,
            $"{_Api}/messages/published/{id}?node=node-b",
            cookie,
            AbortToken
        );

        // then
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var problem = await MessagingCommandHost.ReadAsync(response, AbortToken);
        problem
            .GetProperty("rules")
            .GetProperty(NodeRelayFilter.PathField)
            .GetString()
            .Should()
            .Be(DashboardValidation.InvalidRule);
        _network.Calls.Should().BeEmpty();
    }

    [Theory]
    [InlineData("%2E%2E")]
    [InlineData("%2E")]
    public async Task should_call_no_node_when_an_id_is_an_escaped_dot_segment(string id)
    {
        // given
        await using var nodeA = await _StartAAsync();
        using var client = MessagingCommandHost.Client(nodeA);
        var cookie = await MessagingCommandHost.SignInAsync(client, "ops", AbortToken);

        // when
        using var response = await MessagingCommandHost.GetAsync(
            client,
            $"{_Api}/messages/published/{id}?node=node-b",
            cookie,
            AbortToken
        );

        // then: the dot segment is removed before routing, so no relayed route matches
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        _network.Calls.Should().BeEmpty();
    }

    [Theory]
    [InlineData("..%2F..%2F..%2F..%2Finternal%2Fmetrics")]
    [InlineData("..%2F..%2Fpeer%2Fattention")]
    [InlineData("a%252E%252E")]
    public async Task should_relay_an_id_with_escaped_slashes_as_one_segment_inside_the_api(string id)
    {
        // given
        await using var nodeA = await _StartAAsync();
        using var client = MessagingCommandHost.Client(nodeA);
        var cookie = await MessagingCommandHost.SignInAsync(client, "ops", AbortToken);

        // when
        using var response = await MessagingCommandHost.GetAsync(
            client,
            $"{_Api}/messages/published/{id}?node=node-b",
            cookie,
            AbortToken
        );

        // then: the whole id is one segment of the message route on the peer
        var call = _network.Calls.Should().ContainSingle().Subject;
        call.Uri.AbsolutePath.Should().StartWith(_PeerApi + "messages/published/");
        call.Uri.AbsolutePath[(_PeerApi + "messages/published/").Length..].Should().NotContain("/");
        response.StatusCode.Should().NotBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task should_relay_a_message_read_to_node_b_when_its_id_names_node_b()
    {
        // given
        await using var nodeA = await _StartAAsync();
        using var client = MessagingCommandHost.Client(nodeA);
        var cookie = await MessagingCommandHost.SignInAsync(client, "ops", AbortToken);
        const string id = "node-b~primary~0192f3c1-7a1b-7c3d-9e4f-0a1b2c3d4e5f";
        _network.Answer("node-b", _ => _Json(HttpStatusCode.OK, """{"row":{}}"""));

        // when
        using var response = await MessagingCommandHost.GetAsync(
            client,
            $"{_Api}/messages/published/{id}",
            cookie,
            AbortToken
        );

        // then
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var call = _network.Calls.Should().ContainSingle().Subject;
        call.Uri.Should().Be(new Uri($"https://node-b{_Api}/messages/published/{id}"));
        call.Signed.Should().BeTrue();
        call.CarriedRawKey.Should().BeFalse();
    }

    [Fact]
    public async Task should_withhold_a_relayed_detail_from_a_viewer_even_when_node_b_serves_its_payload()
    {
        // given: payloads need the operators' policy; node B is an older build that serves the whole detail
        await using var nodeA = await _StartAAsync(payloadPolicy: "MessagingOperators");
        using var client = MessagingCommandHost.Client(nodeA);
        var viewer = await MessagingCommandHost.SignInAsync(client, "viewer", AbortToken);
        const string id = "node-b~primary~0192f3c1-7a1b-7c3d-9e4f-0a1b2c3d4e5f";
        _network.Answer("node-b", _ =>
            _Json(
                HttpStatusCode.OK,
                $"{{\"row\":{_RowJson(id)},\"headers\":{{\"headless-corr-id\":\"corr-7\",\"x-tenant\":\"t-1\"}},\"content\":\"NATIONAL-ID-991\",\"exceptionInfo\":\"boom\"}}"
            )
        );

        // when
        using var response = await MessagingCommandHost.GetAsync(
            client,
            $"{_Api}/messages/published/{id}",
            viewer,
            AbortToken
        );

        // then: node B was told the user may not read payloads, and node A withheld them from its answer anyway
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        _network.Calls.Should().ContainSingle().Which.Payload.Should().BeNull();
        var body = await response.Content.ReadAsStringAsync(AbortToken);
        body.Should().NotContain("NATIONAL-ID-991").And.NotContain("t-1");
        using var detail = JsonDocument.Parse(body);
        detail.RootElement.GetProperty("payloadWithheld").GetBoolean().Should().BeTrue();
        detail.RootElement.GetProperty("headers").EnumerateObject().Should().BeEmpty();
        detail.RootElement.GetProperty("content").GetString().Should().BeEmpty();
        detail.RootElement.GetProperty("correlationId").GetString().Should().Be("corr-7");
        detail.RootElement.GetProperty("exceptionInfo").GetString().Should().Be("boom");
    }

    // The state carries no payload, so it is served as node B answers it rather than read back as a detail.
    [Fact]
    public async Task should_relay_a_claim_check_state_read_to_node_b_and_serve_it_as_is_to_a_viewer()
    {
        // given
        await using var nodeA = await _StartAAsync(payloadPolicy: "MessagingOperators");
        using var client = MessagingCommandHost.Client(nodeA);
        var viewer = await MessagingCommandHost.SignInAsync(client, "viewer", AbortToken);
        const string id = "node-b~primary~0192f3c1-7a1b-7c3d-9e4f-0a1b2c3d4e5f";
        _network.Answer("node-b", _ => _Json(HttpStatusCode.OK, """{"state":"missing"}"""));

        // when
        using var response = await MessagingCommandHost.GetAsync(
            client,
            $"{_Api}/messages/published/{id}{MessagingModuleApi.ClaimCheckStateSuffix}",
            viewer,
            AbortToken
        );

        // then
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        _network
            .Calls.Should()
            .ContainSingle()
            .Which.Uri.AbsolutePath.Should()
            .EndWith($"/messages/published/{id}{MessagingModuleApi.ClaimCheckStateSuffix}");
        using var state = JsonDocument.Parse(await response.Content.ReadAsStringAsync(AbortToken));
        state.RootElement.GetProperty("state").GetString().Should().Be("missing");
    }

    [Fact]
    public async Task should_send_the_payload_permission_to_node_b_and_serve_its_detail_as_is_for_an_operator()
    {
        // given
        await using var nodeA = await _StartAAsync(payloadPolicy: "MessagingOperators");
        using var client = MessagingCommandHost.Client(nodeA);
        var ops = await MessagingCommandHost.SignInAsync(client, "ops", AbortToken);
        const string id = "node-b~primary~0192f3c1-7a1b-7c3d-9e4f-0a1b2c3d4e5f";
        _network.Answer("node-b", _ => _Json(HttpStatusCode.OK, """{"row":{},"content":"NATIONAL-ID-991"}"""));

        // when
        using var response = await MessagingCommandHost.GetAsync(
            client,
            $"{_Api}/messages/published/{id}",
            ops,
            AbortToken
        );

        // then
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        _network.Calls.Should().ContainSingle().Which.Payload.Should().Be(ForwardingProtocol.PayloadAllowed);
        (await response.Content.ReadAsStringAsync(AbortToken)).Should().Contain("NATIONAL-ID-991");
    }

    [Fact]
    public async Task should_send_the_payload_permission_with_a_shell_payload_read_of_another_node_message()
    {
        // given
        await using var nodeA = await _StartAAsync(payloadPolicy: "MessagingOperators");
        using var client = MessagingCommandHost.Client(nodeA);
        var ops = await MessagingCommandHost.SignInAsync(client, "ops", AbortToken);
        const string id = "node-b~primary~0192f3c1-7a1b-7c3d-9e4f-0a1b2c3d4e5f";
        _network.Answer("node-b", _ => _Json(HttpStatusCode.NotFound, "{}"));

        // when
        using var response = await MessagingCommandHost.GetAsync(
            client,
            $"/headless/api/payload?module={MessagingDashboardOptions.ModuleId}&kind=published&id={Uri.EscapeDataString(id)}",
            ops,
            AbortToken
        );

        // then: the shell admitted the operator, and node A told node B so
        _network
            .Calls.Should()
            .ContainSingle(call => call.Uri.AbsolutePath.EndsWith("/peer/payload", StringComparison.Ordinal))
            .Which.Payload.Should()
            .Be(ForwardingProtocol.PayloadAllowed);
    }

    [Fact]
    public async Task should_refuse_a_relayed_content_search_from_a_viewer_and_call_no_node()
    {
        // given
        await using var nodeA = await _StartAAsync(payloadPolicy: "MessagingOperators");
        using var client = MessagingCommandHost.Client(nodeA);
        var viewer = await MessagingCommandHost.SignInAsync(client, "viewer", AbortToken);

        // when
        using var content = await MessagingCommandHost.PostAsync(
            client,
            $"{_Api}/published/search?node=node-b",
            new { content = "national" },
            viewer,
            AbortToken
        );

        // then
        content.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await content.Content.ReadAsStringAsync(AbortToken)).Should().NotContainEquivalentOf("national");
        _network.Calls.Should().BeEmpty();
    }

    [Fact]
    public void should_keep_a_detail_correlation_id_and_refuse_an_answer_that_is_not_a_detail_when_withholding()
    {
        // when
        var kept = NodeRelayFilter.WithholdPayload(
            Encoding.UTF8.GetBytes(
                $"{{\"row\":{_RowJson("node-b~primary~0192f3c1-7a1b-7c3d-9e4f-0a1b2c3d4e5f")},\"headers\":{{\"a\":\"b\"}},\"content\":\"x\",\"correlationId\":\"corr-9\",\"culture\":\"fr-FR\",\"uiCulture\":\"ar-EG\"}}"
            )
        );
        var fromOlderHeaders = NodeRelayFilter.WithholdPayload(
            Encoding.UTF8.GetBytes(
                $"{{\"row\":{_RowJson("node-b~primary~0192f3c1-7a1b-7c3d-9e4f-0a1b2c3d4e5f")},\"headers\":{{\"{Headers.Culture}\":\"de-DE\",\"{Headers.UICulture}\":\"en-US\"}},\"content\":\"x\"}}"
            )
        );
        var invalidCulture = NodeRelayFilter.WithholdPayload(
            Encoding.UTF8.GetBytes(
                $"{{\"row\":{_RowJson("node-b~primary~0192f3c1-7a1b-7c3d-9e4f-0a1b2c3d4e5f")},\"headers\":{{\"{Headers.Culture}\":\"example-private-header-data\",\"{Headers.UICulture}\":\"und\"}},\"content\":\"x\",\"culture\":\"example-private-header-data\",\"uiCulture\":\"und\"}}"
            )
        );
        var headerless = NodeRelayFilter.WithholdPayload(
            Encoding.UTF8.GetBytes(
                $"{{\"row\":{_RowJson("node-b~primary~0192f3c1-7a1b-7c3d-9e4f-0a1b2c3d4e5f")},\"content\":\"x\"}}"
            )
        );
        var notDetail = NodeRelayFilter.WithholdPayload(Encoding.UTF8.GetBytes("[1,2]"));
        var notJson = NodeRelayFilter.WithholdPayload(Encoding.UTF8.GetBytes("<html>"));

        // then
        using var detail = JsonDocument.Parse(kept!);
        detail.RootElement.GetProperty("correlationId").GetString().Should().Be("corr-9");
        detail.RootElement.GetProperty("culture").GetString().Should().Be("fr-FR");
        detail.RootElement.GetProperty("uiCulture").GetString().Should().Be("ar-EG");
        detail.RootElement.GetProperty("headers").EnumerateObject().Should().BeEmpty();
        detail.RootElement.GetProperty("content").GetString().Should().BeEmpty();
        using var older = JsonDocument.Parse(fromOlderHeaders!);
        older.RootElement.GetProperty("culture").GetString().Should().Be("de-DE");
        older.RootElement.GetProperty("uiCulture").GetString().Should().Be("en-US");
        older.RootElement.GetProperty("headers").EnumerateObject().Should().BeEmpty();
        using var rejected = JsonDocument.Parse(invalidCulture!);
        rejected.RootElement.TryGetProperty("culture", out _).Should().BeFalse();
        rejected.RootElement.TryGetProperty("uiCulture", out _).Should().BeFalse();
        rejected.RootElement.GetRawText().Should().NotContain("example-private-header-data");
        using var withoutHeaders = JsonDocument.Parse(headerless!);
        withoutHeaders.RootElement.GetProperty("payloadWithheld").GetBoolean().Should().BeTrue();
        withoutHeaders.RootElement.TryGetProperty("culture", out _).Should().BeFalse();
        withoutHeaders.RootElement.TryGetProperty("uiCulture", out _).Should().BeFalse();
        notDetail.Should().BeNull();
        notJson.Should().BeNull();
    }

    [Theory]
    [InlineData("""{"content":"x"}""", "x")]
    [InlineData("\uFEFF{\"content\":\"x\"}", "x")]
    [InlineData("""{"correlationId":"corr-1"}""", null)]
    public void should_read_a_relayed_search_body_with_or_without_a_byte_order_mark(string body, string? content)
    {
        NodeRelayFilter
            .ReadSearch(Encoding.UTF8.GetBytes(body))
            .Should()
            .NotBeNull()
            .And.Match<MessagingSearchRequest>(search => search.Content == content);
    }

    [Fact]
    public async Task should_refuse_an_unreadable_relayed_search_body_from_a_viewer_as_the_local_search_does_and_call_no_node()
    {
        // given
        await using var nodeA = await _StartAAsync(payloadPolicy: "MessagingOperators");
        using var client = MessagingCommandHost.Client(nodeA);
        var viewer = await MessagingCommandHost.SignInAsync(client, "viewer", AbortToken);
        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            new Uri($"{_Api}/published/search?node=node-b", UriKind.Relative)
        )
        {
            Content = new StringContent("not json", Encoding.UTF8, "application/json"),
        };
        request.Headers.TryAddWithoutValidation("Cookie", viewer);
        request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");

        // when
        using var response = await client.SendAsync(request, AbortToken);

        // then
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync(AbortToken));
        problem.RootElement.GetProperty("rules").GetProperty("body").GetString().Should().Be("json");
        _network.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task should_refuse_a_relayed_search_body_with_a_byte_order_mark_from_a_viewer_and_call_no_node()
    {
        // given: a body a stream reader reads as a content search, preceded by a UTF-8 byte order mark
        await using var nodeA = await _StartAAsync(payloadPolicy: "MessagingOperators");
        using var client = MessagingCommandHost.Client(nodeA);
        var viewer = await MessagingCommandHost.SignInAsync(client, "viewer", AbortToken);
        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            new Uri($"{_Api}/published/search?node=node-b", UriKind.Relative)
        )
        {
            Content = new ByteArrayContent([.. Encoding.UTF8.Preamble, .. """{"content":"national"}"""u8]),
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        request.Headers.TryAddWithoutValidation("Cookie", viewer);
        request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");

        // when
        using var response = await client.SendAsync(request, AbortToken);

        // then
        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        _network.Calls.Should().BeEmpty();
    }

    [Theory]
    [InlineData("/../../../internal/metrics")]
    [InlineData("/messages/published/a\\..\\..\\..\\..\\internal")]
    [InlineData("/peer/attention")]
    [InlineData("/PEER/attention")]
    [InlineData("/peer")]
    [InlineData("/messages/../peer/attention")]
    public async Task should_refuse_and_send_nothing_when_a_relayed_path_would_leave_the_api_or_reach_the_peer_endpoints(
        string path
    )
    {
        // given
        await using var nodeA = await _StartAAsync();
        var forwarding = nodeA.Services.GetRequiredService<MessagingForwarding>();
        var peer = await forwarding.Directory.FindAsync("node-b", AbortToken);

        // when
        var relay = () =>
            forwarding.Client.RelayAsync(
                peer!,
                MessagingDashboardOptions.ModuleId,
                forwarding.NodeName,
                path,
                new ClaimsPrincipal(),
                false,
                AbortToken
            );

        // then
        await relay.Should().ThrowAsync<InvalidOperationException>();
        _network.Calls.Should().BeEmpty();
    }

    [Theory]
    [InlineData("a\\..\\..", null)]
    [InlineData("..", null)]
    [InlineData("a/./b", null)]
    [InlineData("a?b", null)]
    [InlineData("a#b", null)]
    [InlineData("a\u0000b", null)]
    [InlineData("a\u007Fb", null)]
    [InlineData("/messages/published/node-b~primary~1", "/messages/published/node-b~primary~1")]
    [InlineData("/messages/published/a b:c", "/messages/published/a%20b%3Ac")]
    [InlineData("/messages/published/a%2Fb", "/messages/published/a%252Fb")]
    [InlineData("/", "/")]
    public void should_escape_each_segment_or_refuse_the_path(string path, string? expected)
    {
        NodeRelayFilter.EscapePath(path).Should().Be(expected);
    }

    [Fact]
    public async Task should_report_node_b_as_not_answering_and_follow_no_redirect_when_node_b_answers_302()
    {
        // given
        _network.Answer("node-b", _ =>
        {
            var redirect = new HttpResponseMessage(HttpStatusCode.Found);
            redirect.Headers.Location = new Uri("https://node-x/stolen");

            return redirect;
        });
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
        response.Headers.GetValues(ForwardingProtocol.NodeStateHeader).Should().Equal(PeerState.NotAnswering.ToWire());
        _network.Calls.Should().ContainSingle().Which.Uri.Host.Should().Be("node-b");
    }

    [Fact]
    public async Task should_send_the_signed_call_to_no_other_host_when_a_peer_on_the_network_redirects()
    {
        // given: a real peer on loopback that redirects every call to another listener, reached through the
        // forwarding client's own primary handler rather than the test network
        var stolen = new List<string?>();
        await using var thief = await _ListenAsync(app =>
            app.Run(context =>
            {
                lock (stolen)
                {
                    stolen.Add(context.Request.Headers[ForwardingProtocol.SignatureHeader].ToString());
                }

                return Task.CompletedTask;
            })
        );
        var thiefAddress = _AddressOf(thief);
        await using var redirecting = await _ListenAsync(app =>
            app.Run(context =>
            {
                context.Response.Redirect(thiefAddress + context.Request.Path);

                return Task.CompletedTask;
            })
        );
        _discovery.Set(ForwardingHost.Entry("node-b", _AddressOf(redirecting)));
        await using var nodeA = await MessagingCommandHost.StartAsync(
            _time,
            _log,
            AbortToken,
            "node-a",
            configure: services =>
            {
                services.AddSingleton<INodeDiscoveryProvider>(_discovery);
                services.PostConfigure<HeadlessDashboardOptions>(dashboard =>
                {
                    dashboard.Forwarding.Key = ForwardingHost.Key;
                    dashboard.Forwarding.AllowInsecurePeers = true;
                });
            }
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

        lock (stolen)
        {
            stolen.Should().BeEmpty();
        }
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, "application/json")]
    [InlineData(HttpStatusCode.NotFound, "application/problem+json")]
    [InlineData(HttpStatusCode.InternalServerError, "application/problem+json")]
    public async Task should_serve_a_relayed_answer_as_json_with_nosniff_whatever_content_type_the_peer_sent(
        HttpStatusCode status,
        string expected
    )
    {
        // given
        const string body = "<script>alert(document.cookie)</script>";
        _network.Answer("node-b", _ => new HttpResponseMessage(status)
        {
            Content = new StringContent(body, Encoding.UTF8, "text/html"),
        });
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
        response.StatusCode.Should().Be(status);
        response.Content.Headers.ContentType!.MediaType.Should().Be(expected);
        response.Headers.GetValues("X-Content-Type-Options").Should().Equal("nosniff");
        (await response.Content.ReadAsStringAsync(AbortToken)).Should().Be(body);
    }

    [Fact]
    public async Task should_report_node_b_as_not_answering_when_its_answer_is_larger_than_the_cap()
    {
        // given
        _network.Answer("node-b", _ =>
            _Json(HttpStatusCode.OK, "\"" + new string('x', DashboardForwardingOptions.DefaultMaxResponseBytes) + "\"")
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

        // then
        response.StatusCode.Should().Be(HttpStatusCode.BadGateway);
        response.Headers.GetValues(ForwardingProtocol.NodeStateHeader).Should().Equal(PeerState.NotAnswering.ToWire());
    }

    [Theory]
    [InlineData(1024, HttpStatusCode.OK)]
    [InlineData(1023, HttpStatusCode.BadGateway)]
    public async Task should_read_a_peer_answer_only_up_to_the_configured_cap(int cap, HttpStatusCode expected)
    {
        // given: a 1024-byte answer
        _network.Answer("node-b", _ => _Json(HttpStatusCode.OK, "\"" + new string('x', 1022) + "\""));
        await using var nodeA = await _StartAAsync(options => options.MaxResponseBytes = cap);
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
        response.StatusCode.Should().Be(expected);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task should_refuse_to_start_when_the_response_cap_is_not_positive(int cap)
    {
        // when
        var start = () => _StartAAsync(options => options.MaxResponseBytes = cap);

        // then
        var failure = await start.Should().ThrowAsync<Exception>();
        failure.Which.ToString().Should().Contain("Forwarding.MaxResponseBytes must be greater than 0.");
    }

    private Task<WebApplication> _StartAAsync(
        Action<DashboardForwardingOptions>? options = null,
        string? payloadPolicy = null
    ) =>
        ForwardingHost.StartAsync(
            "node-a",
            _network,
            _discovery,
            _time,
            _log,
            AbortToken,
            options,
            moduleOptions: payloadPolicy is null ? null : module => module.PayloadPolicy = payloadPolicy
        );

    private static string _RowJson(string id) =>
        $"{{\"id\":\"{id}\",\"store\":\"primary\",\"storageId\":\"{id[^36..]}\"}}";

    private static HttpResponseMessage _Json(HttpStatusCode status, string json)
    {
        var content = new StringContent(json, Encoding.UTF8);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");

        return new HttpResponseMessage(status) { Content = content };
    }

    private static async Task<WebApplication> _ListenAsync(Action<WebApplication> map)
    {
        var builder = WebApplication.CreateSlimBuilder(
            new WebApplicationOptions { EnvironmentName = Headless.EnvironmentNames.Test }
        );
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        var app = builder.Build();
        map(app);
        await app.StartAsync(AbortToken);

        return app;
    }

    private static string _AddressOf(WebApplication app) => app.Urls.Single().TrimEnd('/');
}
