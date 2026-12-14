// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Headless.Dashboard;
using Headless.Messaging;
using Headless.Messaging.Dashboard;
using Headless.Messaging.Internal;
using Headless.Messaging.Persistence;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Tests.Module;

/// <summary>
/// A claimed message in the dashboard: its detail carries the reference and size for every viewer with no read of the
/// claim check, a separate read says whether the body still exists, and the payload read returns the body itself only
/// to a viewer with the payload permission.
/// </summary>
public sealed class MessagingClaimCheckTests : TestBase
{
    private const string _Secret = "ORD-QZX-NATIONAL-ID";
    private const string _MessageName = "orders.placed";
    private const string _Location = "claims/headless-claim-check/orders.placed/0190a1b2c3d4e5f60718293a4b5c6d7e";

    private static readonly byte[] _Body = Encoding.UTF8.GetBytes($$"""{"order":"{{_Secret}}"}""");

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 11, 8, 12, 0, 0, TimeSpan.Zero));
    private readonly RecordingOperatorLog _log = new();
    private readonly DashboardClaimCheck _claimCheck = new();

    [Fact]
    public async Task should_show_the_reference_and_size_to_a_viewer_without_the_body_and_without_reading_the_store()
    {
        // given: payloads need the operators' policy
        await using var app = await _StartAsync();
        var stored = await _StoreClaimedAsync(app);
        using var client = MessagingCommandHost.Client(app);
        var viewer = await MessagingCommandHost.SignInAsync(client, "viewer", AbortToken);
        var ops = await MessagingCommandHost.SignInAsync(client, "ops", AbortToken);

        // when
        var withheld = await _DetailAsync(client, stored, viewer);
        var full = await _DetailAsync(client, stored, ops);

        // then
        withheld.GetProperty("payloadWithheld").GetBoolean().Should().BeTrue();
        withheld.GetProperty("headers").EnumerateObject().Should().BeEmpty();
        withheld.GetProperty("claimCheck").GetProperty("location").GetString().Should().Be(_Location);
        withheld.GetProperty("claimCheck").GetProperty("length").GetInt64().Should().Be(_Body.Length);
        full.GetProperty("claimCheck").GetProperty("location").GetString().Should().Be(_Location);
        _claimCheck.Calls.Should().Be(0);
    }

    [Fact]
    public async Task should_carry_no_claim_check_on_an_inline_message()
    {
        // given
        await using var app = await _StartAsync();
        var stored = await _StoreAsync(app, _Headers(), new { Order = "inline" });
        using var client = MessagingCommandHost.Client(app);
        var ops = await MessagingCommandHost.SignInAsync(client, "ops", AbortToken);

        // when
        var detail = await _DetailAsync(client, stored, ops);

        // then
        detail.TryGetProperty("claimCheck", out var claim).Should().BeFalse(claim.ToString());
    }

    [Fact]
    public async Task should_serve_the_claimed_body_to_an_operator_and_refuse_it_to_a_viewer()
    {
        // given
        await using var app = await _StartAsync();
        var stored = await _StoreClaimedAsync(app);
        using var client = MessagingCommandHost.Client(app);
        var viewer = await MessagingCommandHost.SignInAsync(client, "viewer", AbortToken);
        var ops = await MessagingCommandHost.SignInAsync(client, "ops", AbortToken);

        // when
        using var refused = await MessagingCommandHost.GetAsync(client, _PayloadPath(stored), viewer, AbortToken);
        using var served = await MessagingCommandHost.GetAsync(client, _PayloadPath(stored), ops, AbortToken);

        // then
        refused.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await refused.Content.ReadAsStringAsync(AbortToken)).Should().NotContain(_Secret);
        served.StatusCode.Should().Be(HttpStatusCode.OK);
        var payload = await MessagingCommandHost.ReadAsync(served, AbortToken);
        payload.GetProperty("content").GetString().Should().Be(Encoding.UTF8.GetString(_Body));
        payload.GetProperty("contentType").GetString().Should().Be("application/json");
    }

    [Fact]
    public async Task should_answer_a_claimed_body_that_is_gone_or_altered_as_not_found()
    {
        // given: the store holds bytes that do not match the recorded hash
        _claimCheck.Body = Encoding.UTF8.GetBytes($$"""{"order":"{{_Secret[..^1]}}X"}""");
        await using var app = await _StartAsync();
        var stored = await _StoreClaimedAsync(app);
        using var client = MessagingCommandHost.Client(app);
        var ops = await MessagingCommandHost.SignInAsync(client, "ops", AbortToken);

        // when
        using var altered = await MessagingCommandHost.GetAsync(client, _PayloadPath(stored), ops, AbortToken);
        _claimCheck.Body = null;
        using var gone = await MessagingCommandHost.GetAsync(client, _PayloadPath(stored), ops, AbortToken);

        // then
        altered.StatusCode.Should().Be(HttpStatusCode.NotFound);
        gone.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task should_answer_a_body_over_the_forwarding_cap_as_too_large_without_reading_it()
    {
        // given: a cap smaller than the body
        await using var app = await _StartAsync(maxResponseBytes: _Body.Length - 1);
        var stored = await _StoreClaimedAsync(app);
        using var client = MessagingCommandHost.Client(app);
        var ops = await MessagingCommandHost.SignInAsync(client, "ops", AbortToken);

        // when
        using var response = await MessagingCommandHost.GetAsync(client, _PayloadPath(stored), ops, AbortToken);

        // then
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var payload = await MessagingCommandHost.ReadAsync(response, AbortToken);
        payload.GetProperty("contentType").GetString().Should().Be(MessagingSources.ClaimedBodyTooLargeContentType);
        payload.GetProperty("content").GetString().Should().BeEmpty();
        _claimCheck.Calls.Should().Be(0);
    }

    [Fact]
    public async Task should_answer_a_body_whose_escaped_form_is_over_the_forwarding_cap_as_too_large()
    {
        // given: a cap the raw body fits, but its quotes escaped in the answer do not
        await using var app = await _StartAsync(maxResponseBytes: _Body.Length);
        var stored = await _StoreClaimedAsync(app);
        using var client = MessagingCommandHost.Client(app);
        var ops = await MessagingCommandHost.SignInAsync(client, "ops", AbortToken);

        // when
        using var response = await MessagingCommandHost.GetAsync(client, _PayloadPath(stored), ops, AbortToken);

        // then
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var payload = await MessagingCommandHost.ReadAsync(response, AbortToken);
        payload.GetProperty("contentType").GetString().Should().Be(MessagingSources.ClaimedBodyTooLargeContentType);
        payload.GetProperty("content").GetString().Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_answer_a_claimed_body_this_node_cannot_read_now_as_unavailable_not_gone(bool registered)
    {
        // given: a node with no claim check, or one whose store fails
        if (registered)
        {
            _claimCheck.Fault = new TimeoutException("The blob store timed out.");
        }

        await using var app = await _StartAsync(registerClaimCheck: registered);
        var stored = await _StoreClaimedAsync(app);
        using var client = MessagingCommandHost.Client(app);
        var ops = await MessagingCommandHost.SignInAsync(client, "ops", AbortToken);

        // when
        using var response = await MessagingCommandHost.GetAsync(client, _PayloadPath(stored), ops, AbortToken);

        // then
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var payload = await MessagingCommandHost.ReadAsync(response, AbortToken);
        payload.GetProperty("contentType").GetString().Should().Be(MessagingSources.ClaimedBodyUnavailableContentType);
        payload.GetProperty("content").GetString().Should().BeEmpty();
    }

    [Theory]
    [InlineData(true, MessagingClaimCheckState.Exists)]
    [InlineData(false, MessagingClaimCheckState.Missing)]
    public async Task should_report_whether_the_claimed_body_exists_to_a_viewer(bool exists, string state)
    {
        // given
        if (!exists)
        {
            _claimCheck.Body = null;
        }

        await using var app = await _StartAsync();
        var stored = await _StoreClaimedAsync(app);
        using var client = MessagingCommandHost.Client(app);
        var viewer = await MessagingCommandHost.SignInAsync(client, "viewer", AbortToken);

        // when
        var answer = await _StateAsync(client, stored, viewer);

        // then
        answer.GetProperty("state").GetString().Should().Be(state);
    }

    [Fact]
    public async Task should_report_unknown_when_the_store_fails()
    {
        // given
        _claimCheck.Fault = new TimeoutException("The blob store timed out.");
        await using var app = await _StartAsync();
        var stored = await _StoreClaimedAsync(app);
        using var client = MessagingCommandHost.Client(app);
        var viewer = await MessagingCommandHost.SignInAsync(client, "viewer", AbortToken);

        // when
        var answer = await _StateAsync(client, stored, viewer);

        // then
        answer.GetProperty("state").GetString().Should().Be(MessagingClaimCheckState.Unknown);
    }

    [Fact]
    public async Task should_report_unknown_when_the_store_does_not_answer_within_its_bound()
    {
        // given: a store that answers only once cancelled
        _claimCheck.Hang = true;
        await using var app = await _StartAsync();
        var stored = await _StoreClaimedAsync(app);
        using var client = MessagingCommandHost.Client(app);
        var viewer = await MessagingCommandHost.SignInAsync(client, "viewer", AbortToken);

        // when: the bound passes while the read waits
#pragma warning disable CA2025 // False positive: the read is awaited below, before the client's scope ends; a failed wait fails the test anyway
        var reading = _StateAsync(client, stored, viewer);
#pragma warning restore CA2025
        await _claimCheck.WhenCalledAsync().WaitAsync(AbortToken);
        _time.Advance(MessagingModuleApi.ClaimCheckProbeTimeout);
        var answer = await reading;

        // then
        answer.GetProperty("state").GetString().Should().Be(MessagingClaimCheckState.Unknown);
    }

    [Fact]
    public async Task should_report_unknown_on_a_node_without_a_claim_check()
    {
        // given
        await using var app = await _StartAsync(registerClaimCheck: false);
        var stored = await _StoreClaimedAsync(app);
        using var client = MessagingCommandHost.Client(app);
        var viewer = await MessagingCommandHost.SignInAsync(client, "viewer", AbortToken);

        // when
        var answer = await _StateAsync(client, stored, viewer);

        // then
        answer.GetProperty("state").GetString().Should().Be(MessagingClaimCheckState.Unknown);
    }

    [Fact]
    public async Task should_answer_the_state_of_an_inline_message_as_not_found()
    {
        // given
        await using var app = await _StartAsync();
        var stored = await _StoreAsync(app, _Headers(), new { Order = "inline" });
        using var client = MessagingCommandHost.Client(app);
        var viewer = await MessagingCommandHost.SignInAsync(client, "viewer", AbortToken);

        // when
        using var response = await MessagingCommandHost.GetAsync(client, _StatePath(stored), viewer, AbortToken);

        // then
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task should_not_match_a_content_search_on_text_only_the_claimed_body_holds()
    {
        // given
        await using var app = await _StartAsync();
        await _StoreClaimedAsync(app);
        using var client = MessagingCommandHost.Client(app);
        var ops = await MessagingCommandHost.SignInAsync(client, "ops", AbortToken);

        // when
        using var search = await MessagingCommandHost.PostAsync(
            client,
            "/headless/api/messaging/published/search",
            new { content = "QZX" },
            ops,
            AbortToken
        );

        // then
        search.StatusCode.Should().Be(HttpStatusCode.OK);
        (await MessagingCommandHost.ReadAsync(search, AbortToken)).GetProperty("items").GetArrayLength().Should().Be(0);
    }

    [Fact]
    public void should_keep_the_claim_check_when_withholding_a_relayed_detail_and_read_it_from_older_headers()
    {
        // given: a peer on this build sends the field; an older one sends only the header
        var reference = _Reference().Format();
        const string row =
            """{"id":"node-b~primary~0192f3c1-7a1b-7c3d-9e4f-0a1b2c3d4e5f","store":"primary","storageId":"0192f3c1-7a1b-7c3d-9e4f-0a1b2c3d4e5f"}""";
        var claim = $$"""{"location":"{{_Location}}","length":{{_Body.Length}}}""";
        var current = $$"""{"row":{{row}},"headers":{},"content":"","claimCheck":{{claim}} }""";
        var older = $$"""{"row":{{row}},"headers":{"{{Headers.ClaimCheck}}":"{{reference}}"},"content":"null"}""";
        var inline = $$"""{"row":{{row}},"headers":{"a":"b"},"content":"x"}""";

        // when
        using var fromCurrent = JsonDocument.Parse(NodeRelayFilter.WithholdPayload(Encoding.UTF8.GetBytes(current))!);
        using var fromOlder = JsonDocument.Parse(NodeRelayFilter.WithholdPayload(Encoding.UTF8.GetBytes(older))!);
        using var fromInline = JsonDocument.Parse(NodeRelayFilter.WithholdPayload(Encoding.UTF8.GetBytes(inline))!);

        // then
        fromCurrent.RootElement.GetProperty("claimCheck").GetProperty("location").GetString().Should().Be(_Location);
        fromOlder.RootElement.GetProperty("claimCheck").GetProperty("length").GetInt64().Should().Be(_Body.Length);
        fromOlder.RootElement.GetProperty("headers").EnumerateObject().Should().BeEmpty();
        fromInline.RootElement.TryGetProperty("claimCheck", out _).Should().BeFalse();
    }

    private Task<WebApplication> _StartAsync(bool registerClaimCheck = true, int? maxResponseBytes = null) =>
        MessagingCommandHost.StartAsync(
            _time,
            _log,
            AbortToken,
            configure: services =>
            {
                services.Configure<MessagingDashboardOptions>(options => options.PayloadPolicy = "MessagingOperators");

                if (registerClaimCheck)
                {
                    services.AddSingleton<IMessageClaimCheck>(_claimCheck);
                }

                if (maxResponseBytes is { } cap)
                {
                    services.Configure<HeadlessDashboardOptions>(options => options.Forwarding.MaxResponseBytes = cap);
                }
            }
        );

    private static ClaimCheckReference _Reference() =>
        new(_Location, _Body.Length, Convert.ToHexStringLower(SHA256.HashData(_Body)));

    private static Dictionary<string, string?> _Headers() =>
        new(StringComparer.Ordinal)
        {
            [Headers.MessageId] = Guid.NewGuid().ToString("N"),
            [Headers.MessageName] = _MessageName,
        };

    private static ValueTask<MediumMessage> _StoreClaimedAsync(WebApplication app)
    {
        var headers = _Headers();
        headers[Headers.ClaimCheck] = _Reference().Format();
        return _StoreAsync(app, headers, value: null);
    }

    private static ValueTask<MediumMessage> _StoreAsync(
        WebApplication app,
        Dictionary<string, string?> headers,
        object? value
    ) =>
        app
            .Services.GetRequiredService<IDataStorage>()
            .StoreMessageAsync(_MessageName, new Message(headers, value), cancellationToken: AbortToken);

    private static string _Id(MediumMessage stored) => $"node-a~primary~{stored.StorageId:D}";

    private static string _PayloadPath(MediumMessage stored) =>
        $"/headless/api/payload?module={MessagingDashboardOptions.ModuleId}&kind=published"
        + $"&id={Uri.EscapeDataString(_Id(stored))}";

    private static string _StatePath(MediumMessage stored) =>
        $"/headless/api/messaging/messages/published/{_Id(stored)}{MessagingModuleApi.ClaimCheckStateSuffix}";

    private static async Task<JsonElement> _DetailAsync(HttpClient client, MediumMessage stored, string cookie)
    {
        using var response = await MessagingCommandHost.GetAsync(
            client,
            $"/headless/api/messaging/messages/published/{_Id(stored)}",
            cookie,
            AbortToken
        );
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        return await MessagingCommandHost.ReadAsync(response, AbortToken);
    }

    private static async Task<JsonElement> _StateAsync(HttpClient client, MediumMessage stored, string cookie)
    {
        using var response = await MessagingCommandHost.GetAsync(client, _StatePath(stored), cookie, AbortToken);
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        return await MessagingCommandHost.ReadAsync(response, AbortToken);
    }

    /// <summary>A claim check that holds one body for every location, and fails, hangs, or loses it on cue.</summary>
    private sealed class DashboardClaimCheck : IMessageClaimCheck
    {
        private readonly TaskCompletionSource _called = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _calls;

        public byte[]? Body { get; set; } = _Body;

        public Exception? Fault { get; set; }

        public bool Hang { get; set; }

        public int Calls => Volatile.Read(ref _calls);

        public Task WhenCalledAsync() => _called.Task;

        public ValueTask<string> StoreAsync(
            MessageClaimStoreContext context,
            ReadOnlyMemory<byte> body,
            CancellationToken cancellationToken
        ) => throw new NotSupportedException("The dashboard never stores a body.");

        public async ValueTask<byte[]?> ReadAsync(
            string messageName,
            string location,
            CancellationToken cancellationToken
        )
        {
            await _EnterAsync(cancellationToken);
            return Body;
        }

        public async ValueTask<bool> ExistsAsync(
            string messageName,
            string location,
            CancellationToken cancellationToken
        )
        {
            await _EnterAsync(cancellationToken);
            return Body is not null;
        }

        private async Task _EnterAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            _called.TrySetResult();

            if (Fault is { } fault)
            {
                throw fault;
            }

            if (Hang)
            {
                await new TaskCompletionSource().Task.WaitAsync(cancellationToken);
            }
        }
    }
}
