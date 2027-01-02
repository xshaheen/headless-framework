// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using System.Security.Claims;
using System.Text;
using Headless.Dashboard;
using Headless.Fencing;
using Headless.Notifications;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

public sealed class NotificationsEndpointsTests : TestBase
{
    private static readonly Guid _Id1 = Guid.Parse("01950000-0000-7000-8000-000000000001");
    private static readonly Guid _Id2 = Guid.Parse("01950000-0000-7000-8000-000000000002");
    private static readonly Guid _Id3 = Guid.Parse("01950000-0000-7000-8000-000000000003");
    private static readonly Guid _Id4 = Guid.Parse("01950000-0000-7000-8000-000000000004");

    [Fact]
    public async Task should_return_per_status_counts_filtered_by_scope_and_metadata()
    {
        // given
        await using var host = await NotificationsHost.StartAsync(AbortToken);
        host.FakeInspector!.Records.AddRange([
            NotificationsHost.Record(_Id1, tenantId: "acme", sendStatus: NotificationSendStatus.Sent),
            NotificationsHost.Record(
                _Id2,
                tenantId: "acme",
                channel: NotificationChannels.Sms,
                sendStatus: NotificationSendStatus.Failed,
                deliveryStatus: NotificationDeliveryStatus.None
            ),
            NotificationsHost.Record(
                _Id3,
                tenantId: "",
                channel: NotificationChannels.Push,
                sendStatus: NotificationSendStatus.Unknown,
                deliveryStatus: NotificationDeliveryStatus.None
            ),
            NotificationsHost.Record(
                _Id4,
                tenantId: "globex",
                sendStatus: NotificationSendStatus.Denied,
                deliveryStatus: NotificationDeliveryStatus.None,
                denialReason: "user_opted_out"
            ),
        ]);

        // when
        var (allStatus, allBody) = await host.GetAsync("/counts", AbortToken);
        var (ignoredStatus, ignoredBody) = await host.GetAsync("/counts?sendStatus=Failed", AbortToken);
        var (hostStatus, hostBody) = await host.GetAsync("/counts?scope=host", AbortToken);
        var (tenantStatus, tenantBody) = await host.GetAsync("/counts?scope=tenant&tenant=acme", AbortToken);

        // then
        allStatus.Should().Be(HttpStatusCode.OK);
        allBody.GetProperty("total").GetProperty("count").GetInt32().Should().Be(4);
        allBody.GetProperty("sent").GetProperty("count").GetInt32().Should().Be(1);
        allBody.GetProperty("failed").GetProperty("count").GetInt32().Should().Be(1);
        allBody.GetProperty("unknown").GetProperty("count").GetInt32().Should().Be(1);
        allBody.GetProperty("denied").GetProperty("count").GetInt32().Should().Be(1);

        ignoredStatus.Should().Be(HttpStatusCode.OK);
        ignoredBody.GetProperty("total").GetProperty("count").GetInt32().Should().Be(4);
        ignoredBody.GetProperty("sent").GetProperty("count").GetInt32().Should().Be(1);

        hostStatus.Should().Be(HttpStatusCode.OK);
        hostBody.GetProperty("total").GetProperty("count").GetInt32().Should().Be(1);
        hostBody.GetProperty("unknown").GetProperty("count").GetInt32().Should().Be(1);

        tenantStatus.Should().Be(HttpStatusCode.OK);
        tenantBody.GetProperty("total").GetProperty("count").GetInt32().Should().Be(2);
    }

    [Fact]
    public async Task should_page_sends_with_keyset_cursors_and_clamp_limit()
    {
        // given
        await using var host = await NotificationsHost.StartAsync(AbortToken);
        host.FakeInspector!.Records.AddRange([
            NotificationsHost.Record(_Id1, createdAt: NotificationsHost.Now.AddMinutes(-3)),
            NotificationsHost.Record(_Id2, createdAt: NotificationsHost.Now.AddMinutes(-2)),
            NotificationsHost.Record(_Id3, createdAt: NotificationsHost.Now.AddMinutes(-1)),
        ]);

        // when
        var (firstStatus, firstBody) = await host.GetAsync("/sends?limit=2", AbortToken);
        var nextCursor = firstBody.GetProperty("nextCursor").GetString();
        var (secondStatus, secondBody) = await host.GetAsync(
            $"/sends?limit=2&after={Uri.EscapeDataString(nextCursor!)}",
            AbortToken
        );
        var (clampedHighStatus, _) = await host.GetAsync("/sends?limit=9999", AbortToken);
        var highPageSize = host.FakeInspector.LastPageSize;
        var (clampedLowStatus, _) = await host.GetAsync("/sends?limit=0", AbortToken);
        var lowPageSize = host.FakeInspector.LastPageSize;
        var (clampedNegStatus, _) = await host.GetAsync("/sends?limit=-5", AbortToken);
        var negPageSize = host.FakeInspector.LastPageSize;

        // then
        firstStatus.Should().Be(HttpStatusCode.OK);
        firstBody.GetProperty("items").GetArrayLength().Should().Be(2);
        firstBody.GetProperty("items")[0].GetProperty("id").GetString().Should().Be(_Id3.ToString("D"));
        firstBody.GetProperty("items")[1].GetProperty("id").GetString().Should().Be(_Id2.ToString("D"));
        nextCursor.Should().NotBeNullOrWhiteSpace();

        secondStatus.Should().Be(HttpStatusCode.OK);
        secondBody.GetProperty("items").GetArrayLength().Should().Be(1);
        secondBody.GetProperty("items")[0].GetProperty("id").GetString().Should().Be(_Id1.ToString("D"));
        secondBody.GetProperty("nextCursor").ValueKind.Should().Be(JsonValueKind.Null);

        clampedHighStatus.Should().Be(HttpStatusCode.OK);
        highPageSize.Should().Be(200);
        clampedLowStatus.Should().Be(HttpStatusCode.OK);
        lowPageSize.Should().Be(1);
        clampedNegStatus.Should().Be(HttpStatusCode.OK);
        negPageSize.Should().Be(1);
    }

    [Fact]
    public async Task should_filter_sends_by_every_supported_query_field()
    {
        // given
        await using var host = await NotificationsHost.StartAsync(AbortToken);
        host.FakeInspector!.Records.AddRange([
            NotificationsHost.Record(
                _Id1,
                tenantId: "acme",
                eventId: "evt-1",
                notificationType: "orders.shipped",
                channel: NotificationChannels.Sms,
                recipientKind: "customer",
                recipientId: "c-42",
                locale: "ar-EG",
                sendStatus: NotificationSendStatus.Sent,
                deliveryStatus: NotificationDeliveryStatus.Delivered
            ),
            NotificationsHost.Record(
                _Id2,
                tenantId: "acme",
                eventId: "evt-2",
                notificationType: "orders.cancelled",
                channel: NotificationChannels.Email,
                recipientKind: "user",
                recipientId: "u-9",
                locale: "en-US",
                sendStatus: NotificationSendStatus.Failed,
                deliveryStatus: NotificationDeliveryStatus.Bounced
            ),
        ]);

        // when
        var (status, body) = await host.GetAsync(
            "/sends?scope=tenant&tenant=acme&eventId=evt-1&notificationType=orders.shipped&channel=sms&recipientKind=customer&recipientId=c-42&locale=ar-EG&sendStatus=Sent&deliveryStatus=Delivered",
            AbortToken
        );

        // then
        status.Should().Be(HttpStatusCode.OK);
        body.GetProperty("items").GetArrayLength().Should().Be(1);
        body.GetProperty("items")[0].GetProperty("id").GetString().Should().Be(_Id1.ToString("D"));
    }

    [Fact]
    public async Task should_count_list_and_show_the_due_time_of_cancelled_sends()
    {
        // given
        var dueAt = NotificationsHost.Now.AddDays(3);
        await using var host = await NotificationsHost.StartAsync(AbortToken);
        host.FakeInspector!.Records.AddRange([
            NotificationsHost.Record(_Id1, sendStatus: NotificationSendStatus.Denied),
            NotificationsHost.Record(
                _Id2,
                sendStatus: NotificationSendStatus.Cancelled,
                deliveryStatus: NotificationDeliveryStatus.None,
                dueAt: dueAt
            ),
        ]);

        // when
        var (_, counts) = await host.GetAsync("/counts", AbortToken);
        var (listStatus, list) = await host.GetAsync("/sends?sendStatus=cancelled", AbortToken);
        var (_, detail) = await host.GetAsync($"/sends/{_Id2:D}", AbortToken);
        var (badStatus, bad) = await host.GetAsync("/sends?sendStatus=Bogus", AbortToken);

        // then
        counts.GetProperty("cancelled").GetProperty("count").GetInt32().Should().Be(1);
        counts.GetProperty("denied").GetProperty("count").GetInt32().Should().Be(1);
        listStatus.Should().Be(HttpStatusCode.OK);
        list.GetProperty("items").GetArrayLength().Should().Be(1);
        list.GetProperty("items")[0].GetProperty("id").GetString().Should().Be(_Id2.ToString("D"));
        detail.GetProperty("sendStatus").GetString().Should().Be("Cancelled");
        detail.GetProperty("dueAt").GetDateTimeOffset().Should().Be(dueAt);
        badStatus.Should().Be(HttpStatusCode.BadRequest);
        bad.GetProperty("errors").GetProperty("sendStatus")[0].GetString().Should().Contain("Cancelled");
    }

    [Fact]
    public async Task should_filter_sends_and_counts_by_reference_and_creation_time()
    {
        // given
        var receipt = new NotificationReference("receipt", "42");
        var start = NotificationsHost.Now.AddMinutes(-10);
        await using var host = await NotificationsHost.StartAsync(AbortToken);
        host.FakeInspector!.Records.AddRange([
            NotificationsHost.Record(_Id1, reference: receipt, createdAt: start.AddSeconds(-1)),
            NotificationsHost.Record(_Id2, reference: receipt, createdAt: start),
            NotificationsHost.Record(_Id3, reference: receipt, createdAt: start.AddMinutes(5)),
            NotificationsHost.Record(_Id4, reference: receipt with { Kind = "invoice" }, createdAt: start),
        ]);
        var query =
            $"?referenceKind=receipt&referenceId=42&createdFrom={start:yyyy-MM-ddTHH:mm:ss.fffZ}&createdBefore={start.AddMinutes(5):yyyy-MM-ddTHH:mm:ssZ}";

        // when
        var (status, body) = await host.GetAsync($"/sends{query}", AbortToken);
        var (countsStatus, countsBody) = await host.GetAsync($"/counts{query}", AbortToken);

        // then
        status.Should().Be(HttpStatusCode.OK);
        body.GetProperty("items").GetArrayLength().Should().Be(1);
        body.GetProperty("items")[0].GetProperty("id").GetString().Should().Be(_Id2.ToString("D"));
        countsStatus.Should().Be(HttpStatusCode.OK);
        countsBody.GetProperty("total").GetProperty("count").GetInt32().Should().Be(1);
    }

    [Fact]
    public async Task should_return_single_send_detail_without_exposing_callback_token()
    {
        // given
        const string secretToken = "super-secret-callback-token-192bit";
        await using var host = await NotificationsHost.StartAsync(AbortToken);
        host.FakeInspector!.Records.Add(
            NotificationsHost.Record(
                _Id1,
                callbackToken: secretToken,
                failureKind: "Timeout",
                failureError: "Provider timed out",
                failureCode: "504",
                deliveryFailureCode: "General",
                reference: new NotificationReference("receipt", "42"),
                sendStatus: NotificationSendStatus.Unknown,
                leaseState: RowLeaseState.Abandoned
            )
        );

        // when
        var (status, body) = await host.GetAsync($"/sends/{_Id1:D}", AbortToken);

        // then
        status.Should().Be(HttpStatusCode.OK);
        body.GetProperty("id").GetString().Should().Be(_Id1.ToString("D"));
        body.GetProperty("hasCallbackToken").GetBoolean().Should().BeTrue();
        body.TryGetProperty("callbackToken", out _).Should().BeFalse();
        body.GetRawText().Should().NotContain(secretToken);
        body.GetProperty("leaseState").GetString().Should().Be("Abandoned");
        body.GetProperty("senderName").GetString().Should().Be("transactional");
        body.GetProperty("isCritical").GetBoolean().Should().BeTrue();
        body.GetProperty("failureCode").GetString().Should().Be("504");
        body.GetProperty("deliveryFailureCode").GetString().Should().Be("General");
        body.GetProperty("referenceKind").GetString().Should().Be("receipt");
        body.GetProperty("referenceId").GetString().Should().Be("42");
    }

    [Fact]
    public async Task should_return_not_found_for_an_unknown_send_id()
    {
        // given
        await using var host = await NotificationsHost.StartAsync(AbortToken);

        // when
        var (status, body) = await host.GetAsync($"/sends/{_Id1:D}", AbortToken);

        // then
        status.Should().Be(HttpStatusCode.NotFound);
        body.GetProperty("detail").GetString().Should().Contain("No notification send");
    }

    [Theory]
    [InlineData("/sends?scope=invalid", "scope")]
    [InlineData("/sends?tenant=acme", "tenant")]
    [InlineData("/sends?scope=host&tenant=acme", "tenant")]
    [InlineData("/sends?scope=tenant", "tenant")]
    [InlineData("/sends?sendStatus=99", "sendStatus")]
    [InlineData("/sends?sendStatus=Bogus", "sendStatus")]
    [InlineData("/sends?deliveryStatus=1", "deliveryStatus")]
    [InlineData("/sends?deliveryStatus=Bogus", "deliveryStatus")]
    [InlineData("/sends?after=not-a-cursor", "after")]
    [InlineData("/sends?limit=abc", "limit")]
    [InlineData("/sends?channel=%20email", "channel")]
    [InlineData("/sends?channel=email%00", "channel")]
    [InlineData("/sends?locale=aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", "locale")]
    [InlineData("/sends?referenceKind=receipt", "referenceId")]
    [InlineData("/sends?referenceId=42", "referenceKind")]
    [InlineData("/sends?referenceKind=receipt&referenceId=%2042", "referenceId")]
    [InlineData("/sends?createdFrom=yesterday", "createdFrom")]
    [InlineData("/sends?createdBefore=2026-11-27", "createdBefore")]
    [InlineData("/sends?createdFrom=2026-11-27T10:00:00Z&createdBefore=2026-11-27T10:00:00Z", "createdBefore")]
    [InlineData("/counts?referenceKind=receipt", "referenceId")]
    [InlineData("/sends/not-a-guid", "id")]
    [InlineData("/sends/00000000-0000-0000-0000-000000000000", "id")]
    [InlineData("/counts?scope=invalid", "scope")]
    [InlineData("/counts?deliveryStatus=Bogus", "deliveryStatus")]
    public async Task should_refuse_invalid_query_and_route_inputs_with_400_naming_the_field(string path, string field)
    {
        // given
        await using var host = await NotificationsHost.StartAsync(AbortToken);

        // when
        var (status, body) = await host.GetAsync(path, AbortToken);

        // then
        status.Should().Be(HttpStatusCode.BadRequest);
        body.GetProperty("errors").TryGetProperty(field, out _).Should().BeTrue();
    }

    [Theory]
    [InlineData("/counts")]
    [InlineData("/sends")]
    [InlineData("/sends/01950000-0000-7000-8000-000000000001")]
    public async Task should_return_503_with_fixed_message_when_store_throws_without_leaking_exception_text(string path)
    {
        // given
        await using var host = await NotificationsHost.StartAsync(AbortToken);
        host.FakeInspector!.Fault = new InvalidOperationException("SELECT * FROM notification_sends password=secret");

        // when
        var (status, body) = await host.GetAsync(path, AbortToken);

        // then
        status.Should().Be(HttpStatusCode.ServiceUnavailable);
        body.GetProperty("detail").GetString().Should().Be(NotificationsEndpoints.Unavailable);
        body.GetRawText().Should().NotContain("password=secret");
    }

    [Fact]
    public async Task should_report_sidebar_counts_and_resolve_exact_send_guid_only()
    {
        // given
        await using var host = await NotificationsHost.StartAsync(AbortToken);
        host.FakeInspector!.Records.AddRange([
            NotificationsHost.Record(_Id1, notificationType: "orders.shipped", channel: NotificationChannels.Email),
            NotificationsHost.Record(_Id2, notificationType: "orders.shipped", channel: NotificationChannels.Sms),
        ]);

        var cookie = await host.SignInAsync("viewer", AbortToken);

        // when: sidebar count via shell counts endpoint
        using var countsResponse = await host.SendAsync(
            HttpMethod.Get,
            "/headless/api/counts?product=platform",
            cookie,
            AbortToken
        );
        var countsBody = JsonElement.Parse(await countsResponse.Content.ReadAsStringAsync(AbortToken));

        // when: exact GUID resolve via shell resolve endpoint
        using var matchContent = new StringContent($$"""{"query":"{{_Id1:D}}"}""", Encoding.UTF8, "application/json");
        using var matchResponse = await host.SendAsync(
            HttpMethod.Post,
            "/headless/api/resolve",
            cookie,
            AbortToken,
            matchContent
        );
        var matchBody = JsonElement.Parse(await matchResponse.Content.ReadAsStringAsync(AbortToken));

        // when: non-GUID text resolves nothing
        var module = host.App.Services.GetRequiredService<NotificationsModule>();
        var nonGuidMatches = await module.ResolveAsync(
            new DashboardResolveRequest { Query = "orders.shipped", User = new ClaimsPrincipal() },
            AbortToken
        );

        // then
        countsResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        countsBody.GetProperty("counts").GetProperty("sends").GetProperty("count").GetInt32().Should().Be(2);

        matchResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var moduleItems = matchBody.GetProperty("modules")[0].GetProperty("items");
        moduleItems.GetArrayLength().Should().Be(1);
        moduleItems[0].GetProperty("target").GetProperty("kind").GetString().Should().Be("notification-send");
        moduleItems[0].GetProperty("target").GetProperty("id").GetString().Should().Be(_Id1.ToString("D"));

        nonGuidMatches.Should().BeEmpty();
        module.Should().NotBeAssignableTo<IDashboardCommandSource>();
    }
}
