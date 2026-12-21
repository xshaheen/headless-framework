// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using Headless.Messaging;
using Headless.Messaging.Dashboard;
using Headless.Messaging.Persistence;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Tests.Module;

/// <summary>
/// The module's payload policy under host authentication: a user who may view but not read payloads sees each message
/// without its headers and body, keeps its correlation id and failure, and cannot search or operate over content.
/// </summary>
public sealed class MessagingPayloadPolicyTests : TestBase
{
    private const string _Secret = "ORD-QZX-NATIONAL-ID";
    private const string _CorrelationId = "corr-7";
    private const string _Culture = "fr-FR";
    private const string _UICulture = "ar-EG";

    // Holds a role no test user signs in with, so every user is refused the payloads.
    private const string _NobodyPolicy = "PrivacyOfficers";

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 11, 8, 12, 0, 0, TimeSpan.Zero));
    private readonly RecordingOperatorLog _log = new();

    [Fact]
    public async Task should_withhold_headers_and_body_from_a_viewer_and_keep_the_correlation_id()
    {
        // given: payloads need the operators' policy, so the viewer may view but not read them
        await using var app = await _StartAsync(payloadPolicy: "MessagingOperators");
        var stored = await _StorePublishedAsync(app);
        using var client = MessagingCommandHost.Client(app);
        var viewer = await MessagingCommandHost.SignInAsync(client, "viewer", AbortToken);
        var ops = await MessagingCommandHost.SignInAsync(client, "ops", AbortToken);

        // when
        var withheld = await _DetailAsync(client, stored, viewer);
        var full = await _DetailAsync(client, stored, ops);

        // then: the viewer gets the row, its correlation id, and its culture, flagged, without a header or body byte
        withheld.GetProperty("payloadWithheld").GetBoolean().Should().BeTrue();
        withheld.GetProperty("headers").EnumerateObject().Should().BeEmpty();
        withheld.GetProperty("content").GetString().Should().BeEmpty();
        withheld.GetProperty("correlationId").GetString().Should().Be(_CorrelationId);
        withheld.GetProperty("culture").GetString().Should().Be(_Culture);
        withheld.GetProperty("uiCulture").GetString().Should().Be(_UICulture);
        withheld.GetProperty("row").GetProperty("storageId").GetGuid().Should().Be(stored.StorageId);
        withheld.GetRawText().Should().NotContain(_Secret);

        // then: the operator reads both
        full.GetProperty("payloadWithheld").GetBoolean().Should().BeFalse();
        full.GetProperty("content").GetString().Should().Contain(_Secret);
        full.GetProperty("headers").GetProperty(Headers.CorrelationId).GetString().Should().Be(_CorrelationId);
        full.GetProperty("correlationId").GetString().Should().Be(_CorrelationId);
        full.GetProperty("culture").GetString().Should().Be(_Culture);
        full.GetProperty("uiCulture").GetString().Should().Be(_UICulture);
    }

    [Fact]
    public async Task should_not_expose_unvalidated_culture_header_text_when_withholding_payloads()
    {
        // given: an inbound message carries arbitrary invalid text in culture headers
        await using var app = await _StartAsync(payloadPolicy: "MessagingOperators");
        const string arbitraryText = "example-private-header-data";
        var headers = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [Headers.MessageId] = Guid.NewGuid().ToString("N"),
            [Headers.MessageName] = "orders.placed",
            [Headers.CorrelationId] = _CorrelationId,
            [Headers.Culture] = arbitraryText,
            [Headers.UICulture] = "und",
        };
        var stored = await app
            .Services.GetRequiredService<IDataStorage>()
            .StoreMessageAsync(
                "orders.placed",
                new Message(headers, new { Order = _Secret }),
                cancellationToken: AbortToken
            );
        using var client = MessagingCommandHost.Client(app);
        var viewer = await MessagingCommandHost.SignInAsync(client, "viewer", AbortToken);
        var ops = await MessagingCommandHost.SignInAsync(client, "ops", AbortToken);

        // when
        var withheld = await _DetailAsync(client, stored, viewer);
        var full = await _DetailAsync(client, stored, ops);

        // then: invalid values are omitted from top-level culture metadata and never leaked to withheld viewers
        withheld.GetProperty("payloadWithheld").GetBoolean().Should().BeTrue();
        withheld.TryGetProperty("culture", out _).Should().BeFalse();
        withheld.TryGetProperty("uiCulture", out _).Should().BeFalse();
        withheld.GetRawText().Should().NotContain(arbitraryText);

        // then: authorized payload readers still see the raw stored header inside headers, not as validated culture
        full.TryGetProperty("culture", out _).Should().BeFalse();
        full.TryGetProperty("uiCulture", out _).Should().BeFalse();
        full.GetProperty("headers").GetProperty(Headers.Culture).GetString().Should().Be(arbitraryText);
    }

    [Fact]
    public async Task should_serve_payloads_to_every_viewer_when_no_payload_policy_is_set()
    {
        // given: no payload policy, so the view policy decides
        await using var app = await _StartAsync(payloadPolicy: null);
        var stored = await _StorePublishedAsync(app);
        using var client = MessagingCommandHost.Client(app);
        var viewer = await MessagingCommandHost.SignInAsync(client, "viewer", AbortToken);

        // when
        var detail = await _DetailAsync(client, stored, viewer);
        using var search = await _SearchAsync(client, viewer, new { content = "qzx" });

        // then
        detail.GetProperty("payloadWithheld").GetBoolean().Should().BeFalse();
        detail.GetProperty("content").GetString().Should().Contain(_Secret);
        search.StatusCode.Should().Be(HttpStatusCode.OK);
        var info = await _InfoAsync(client, viewer);
        info.GetProperty("modules")
            .GetProperty(MessagingDashboardOptions.ModuleId)
            .GetProperty("canReadPayload")
            .GetBoolean()
            .Should()
            .BeTrue();
    }

    [Fact]
    public async Task should_refuse_a_content_search_from_a_viewer_and_still_search_by_correlation_id()
    {
        // given
        await using var app = await _StartAsync(payloadPolicy: "MessagingOperators");
        var stored = await _StorePublishedAsync(app);
        using var client = MessagingCommandHost.Client(app);
        var viewer = await MessagingCommandHost.SignInAsync(client, "viewer", AbortToken);

        // when
        using var content = await _SearchAsync(client, viewer, new { content = "qzx" });
        using var correlation = await _SearchAsync(client, viewer, new { correlationId = _CorrelationId });

        // then: the content search is refused without naming the text; the correlation search finds the row
        content.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        var problem = await content.Content.ReadAsStringAsync(AbortToken);
        problem.Should().Contain("Needs payload permission").And.NotContainEquivalentOf("qzx");
        correlation.StatusCode.Should().Be(HttpStatusCode.OK);
        var items = (await MessagingCommandHost.ReadAsync(correlation, AbortToken)).GetProperty("items");
        items.GetArrayLength().Should().Be(1);
        items[0].GetProperty("storageId").GetGuid().Should().Be(stored.StorageId);
    }

    [Fact]
    public async Task should_report_the_payload_permission_in_the_session_for_each_user()
    {
        // given
        await using var app = await _StartAsync(payloadPolicy: "MessagingOperators");
        using var client = MessagingCommandHost.Client(app);
        var viewer = await MessagingCommandHost.SignInAsync(client, "viewer", AbortToken);
        var ops = await MessagingCommandHost.SignInAsync(client, "ops", AbortToken);

        // when
        var viewerModule = (await _InfoAsync(client, viewer))
            .GetProperty("modules")
            .GetProperty(MessagingDashboardOptions.ModuleId);
        var opsModule = (await _InfoAsync(client, ops))
            .GetProperty("modules")
            .GetProperty(MessagingDashboardOptions.ModuleId);

        // then
        viewerModule.GetProperty("canView").GetBoolean().Should().BeTrue();
        viewerModule.GetProperty("canReadPayload").GetBoolean().Should().BeFalse();
        opsModule.GetProperty("canReadPayload").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task should_refuse_a_shell_payload_read_from_a_user_without_the_payload_policy()
    {
        // given
        await using var app = await _StartAsync(payloadPolicy: "MessagingOperators");
        var stored = await _StorePublishedAsync(app);
        using var client = MessagingCommandHost.Client(app);
        var viewer = await MessagingCommandHost.SignInAsync(client, "viewer", AbortToken);
        var ops = await MessagingCommandHost.SignInAsync(client, "ops", AbortToken);
        var path =
            $"/headless/api/payload?module={MessagingDashboardOptions.ModuleId}&kind=published"
            + $"&id={Uri.EscapeDataString(_Id(stored))}";

        // when
        using var refused = await MessagingCommandHost.GetAsync(client, path, viewer, AbortToken);
        using var served = await MessagingCommandHost.GetAsync(client, path, ops, AbortToken);

        // then
        refused.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await refused.Content.ReadAsStringAsync(AbortToken)).Should().NotContain(_Secret);
        served.StatusCode.Should().Be(HttpStatusCode.OK);
        (await served.Content.ReadAsStringAsync(AbortToken)).Should().Contain("QZX");
    }

    [Fact]
    public async Task should_refuse_an_operation_over_a_content_search_from_an_operator_without_the_payload_policy()
    {
        // given: nobody passes the payload policy, so the operator may operate but not read payloads
        await using var app = await _StartAsync(payloadPolicy: _NobodyPolicy);
        await MessagingCommandHost.InboxFailureAsync(
            app.Services.GetRequiredService<IDataStorage>(),
            "order-1",
            $$$"""{"Headers":{},"Value":{"order":"{{{_Secret}}}"}}""",
            AbortToken
        );
        using var client = MessagingCommandHost.Client(app);
        var ops = await MessagingCommandHost.SignInAsync(client, "ops", AbortToken);

        // when
        using var content = await _ConfirmAsync(client, ops, new { status = "Failed", content = "qzx" });
        using var status = await _ConfirmAsync(client, ops, new { status = "Failed" });

        // then: the content scope is refused before any row is read; the same scope without content confirms
        content.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var problem = await content.Content.ReadAsStringAsync(AbortToken);
        problem.Should().Contain("Needs payload permission").And.NotContainEquivalentOf("qzx");
        status.StatusCode.Should().Be(HttpStatusCode.OK);
        (await MessagingCommandHost.ReadAsync(status, AbortToken)).GetProperty("count").GetInt64().Should().Be(1);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("", true)]
    [InlineData("PrivacyOfficers", true)]
    [InlineData("  ", false)]
    public void should_accept_an_empty_or_named_payload_policy_and_refuse_white_space(string? policy, bool valid)
    {
        // when
        var result = new MessagingDashboardOptionsValidator().Validate(
            new MessagingDashboardOptions { PayloadPolicy = policy }
        );

        // then: white space names no host policy, so it fails at startup rather than on every request
        result
            .Errors.Exists(static e =>
                string.Equals(e.PropertyName, nameof(MessagingDashboardOptions.PayloadPolicy), StringComparison.Ordinal)
            )
            .Should()
            .Be(!valid);
    }

    private Task<WebApplication> _StartAsync(string? payloadPolicy) =>
        MessagingCommandHost.StartAsync(_time, _log, AbortToken, configure: services =>
        {
            services.AddAuthorizationBuilder().AddPolicy(_NobodyPolicy, policy => policy.RequireRole("privacy"));
            services.Configure<MessagingDashboardOptions>(options => options.PayloadPolicy = payloadPolicy);
        });

    private async Task<MediumMessage> _StorePublishedAsync(WebApplication app)
    {
        var headers = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [Headers.MessageId] = Guid.NewGuid().ToString("N"),
            [Headers.MessageName] = "orders.placed",
            [Headers.CorrelationId] = _CorrelationId,
            [Headers.Culture] = _Culture,
            [Headers.UICulture] = _UICulture,
        };

        return await app
            .Services.GetRequiredService<IDataStorage>()
            .StoreMessageAsync(
                "orders.placed",
                new Message(headers, new { Order = _Secret }),
                cancellationToken: AbortToken
            );
    }

    private static string _Id(MediumMessage stored) => $"node-a~primary~{stored.StorageId:D}";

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

    private static Task<HttpResponseMessage> _SearchAsync(HttpClient client, string cookie, object body) =>
        MessagingCommandHost.PostAsync(client, "/headless/api/messaging/published/search", body, cookie, AbortToken);

    private static Task<HttpResponseMessage> _ConfirmAsync(HttpClient client, string cookie, object filter) =>
        MessagingCommandHost.PostAsync(
            client,
            $"{MessagingCommandHost.Commands}/{MessagingCommands.ReExecuteId}/confirm",
            new { filter, reason = "card service back" },
            cookie,
            AbortToken
        );

    private static async Task<JsonElement> _InfoAsync(HttpClient client, string cookie)
    {
        using var response = await MessagingCommandHost.GetAsync(client, "/headless/api/auth/info", cookie, AbortToken);
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        return await MessagingCommandHost.ReadAsync(response, AbortToken);
    }
}
