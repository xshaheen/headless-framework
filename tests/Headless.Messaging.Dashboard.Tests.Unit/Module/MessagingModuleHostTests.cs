// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using Headless.Dashboard;
using Headless.Jobs;
using Headless.Messaging;
using Headless.Messaging.Dashboard;
using Headless.Messaging.Persistence;
using Headless.Primitives;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace Tests.Module;

/// <summary>
/// The Messaging module registered with <c>AddMessaging()</c> on a real host: it serves beside the Jobs module, fails
/// a host without Headless Messaging at start naming the missing call, and answers counts, lookups, and its own API.
/// </summary>
public sealed class MessagingModuleHostTests : TestBase
{
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 11, 8, 12, 0, 0, TimeSpan.Zero));

    [Fact]
    public async Task should_serve_the_jobs_and_messaging_modules_under_one_base_path()
    {
        // given
        await using var app = await MessagingModuleTestHost.StartAsync(_time, AbortToken, addJobs: true);
        using var client = app.GetTestClient();

        // when
        var messaging = await MessagingModuleTestHost.GetJsonAsync(
            client,
            "/headless/api/counts?product=messaging",
            AbortToken
        );
        var jobs = await MessagingModuleTestHost.GetJsonAsync(client, "/headless/api/counts?product=jobs", AbortToken);
        var nodes = await MessagingModuleTestHost.GetJsonAsync(
            client,
            MessagingModuleTestHost.Api + "/nodes",
            AbortToken
        );

        // then
        messaging.GetProperty("product").GetString().Should().Be("messaging");
        messaging.GetProperty("counts").TryGetProperty(MessagingCounts.ReceivedFailed, out _).Should().BeTrue();
        jobs.GetProperty("product").GetString().Should().Be("jobs");
        jobs.GetProperty("counts").TryGetProperty("Failed", out _).Should().BeTrue();
        var node = nodes.GetProperty("items").EnumerateArray().Should().ContainSingle().Subject;
        node.GetProperty("name").GetString().Should().Be("node-a");
        node.GetProperty("stores").EnumerateArray().Select(static store => store.GetString()).Should().Equal("primary");
    }

    [Fact]
    public async Task should_fail_at_startup_naming_add_headless_messaging_when_messaging_is_not_registered()
    {
        // when
        var start = () => MessagingModuleTestHost.StartAsync(_time, AbortToken, addMessaging: false);

        // then
        (await start.Should().ThrowAsync<Exception>()).Which.Message.Should().Contain("AddHeadlessMessaging");
    }

    [Fact]
    public async Task should_build_a_host_with_jobs_and_both_dashboards_that_validates_every_registration()
    {
        // given
        var builder = WebApplication.CreateSlimBuilder();
        builder.Host.UseDefaultServiceProvider(options =>
        {
            options.ValidateOnBuild = true;
            options.ValidateScopes = true;
        });
        builder.Services.AddHeadlessMessaging(setup =>
        {
            setup.UseInMemory();
            setup.UseInMemoryStorage();
            setup.AddRequestReply();
        });
        builder.Services.AddHeadlessJobs(static _ => { });
        builder.Services.AddHeadlessDashboard(dashboard =>
            dashboard.WithNoAuth().AddJobs().AddMessaging(options => options.NodeName = "node-a")
        );

        // when
        var act = () => builder.Build();

        // then
        await using var app = act.Should().NotThrow().Subject;
    }

    [Theory]
    [InlineData(2.0, "StoreTimeout (2 s) must be shorter than the dashboard's AggregationTimeout (2 s)")]
    [InlineData(2.5, "StoreTimeout (2.5 s) must be shorter than the dashboard's AggregationTimeout (2 s)")]
    public async Task should_fail_at_startup_when_the_store_timeout_is_not_shorter_than_the_aggregation_timeout(
        double storeSeconds,
        string expected
    )
    {
        // when: the shell keeps its 2-second window
        var start = () =>
            MessagingModuleTestHost.StartAsync(_time, AbortToken, configure: services =>
                services.PostConfigure<MessagingDashboardOptions>(options =>
                    options.StoreTimeout = TimeSpan.FromSeconds(storeSeconds)
                )
            );

        // then
        (await start.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain(expected);
    }

    [Fact]
    public async Task should_start_with_a_long_store_timeout_when_the_aggregation_timeout_is_raised_above_it()
    {
        // given
        await using var app = await MessagingModuleTestHost.StartAsync(_time, AbortToken, configure: static services =>
        {
            services.PostConfigure<MessagingDashboardOptions>(static options =>
                options.StoreTimeout = TimeSpan.FromSeconds(3)
            );
            services.Configure<HeadlessDashboardOptions>(static options =>
                options.AggregationTimeout = TimeSpan.FromSeconds(4)
            );
        });
        using var client = app.GetTestClient();

        // when
        var counts = await MessagingModuleTestHost.GetJsonAsync(
            client,
            "/headless/api/counts?product=messaging",
            AbortToken
        );

        // then
        counts.GetProperty("product").GetString().Should().Be("messaging");
    }

    [Fact]
    public async Task should_answer_every_sidebar_count_from_the_store_in_one_request()
    {
        // given
        await using var app = await MessagingModuleTestHost.StartAsync(_time, AbortToken);
        var storage = app.Services.GetRequiredService<IDataStorage>();
        await MessagingRows.ReceivedFailureAsync(storage, "m-1", cancellationToken: AbortToken);
        await MessagingRows.ReceivedFailureAsync(storage, "m-2", cancellationToken: AbortToken);
        await MessagingRows.PublishedAsync(storage, "p-1", StatusName.Succeeded, AbortToken);
        await MessagingRows.PublishedAsync(storage, "p-2", StatusName.Scheduled, AbortToken);
        using var client = app.GetTestClient();

        // when
        var body = await MessagingModuleTestHost.GetJsonAsync(
            client,
            "/headless/api/counts?product=messaging",
            AbortToken
        );

        // then
        var counts = body.GetProperty("counts");
        counts.GetProperty("received.failed").GetProperty("count").GetInt64().Should().Be(2);
        counts.GetProperty("received.all").GetProperty("count").GetInt64().Should().Be(2);
        counts.GetProperty("received.retrying").GetProperty("count").GetInt64().Should().Be(0);
        counts.GetProperty("published.succeeded").GetProperty("count").GetInt64().Should().Be(1);
        counts.GetProperty("published.scheduled").GetProperty("count").GetInt64().Should().Be(1);
        counts.GetProperty("published.all").GetProperty("count").GetInt64().Should().Be(2);
        counts.GetProperty("published.failed").GetProperty("count").GetInt64().Should().Be(0);
        body.GetProperty("stale").GetArrayLength().Should().Be(0);
    }

    [Fact]
    public async Task should_find_a_received_row_by_its_storage_id_and_by_its_message_id()
    {
        // given
        await using var app = await MessagingModuleTestHost.StartAsync(_time, AbortToken);
        var storage = app.Services.GetRequiredService<IDataStorage>();
        var row = await MessagingRows.ReceivedFailureAsync(storage, "order-7", cancellationToken: AbortToken);
        await MessagingRows.ReceivedFailureAsync(storage, "order-7 ", cancellationToken: AbortToken);
        using var client = app.GetTestClient();
        var expected = $"node-a~primary~{row.StorageId:D}";

        // when
        var byStorageId = await MessagingModuleTestHost.PostJsonAsync(
            client,
            "/headless/api/resolve",
            new { query = row.StorageId.ToString("D") },
            AbortToken
        );
        var byMessageId = await MessagingModuleTestHost.PostJsonAsync(
            client,
            "/headless/api/resolve",
            new { query = "order-7" },
            AbortToken
        );

        // then: the message id with a trailing space is another message
        _Ids(byStorageId).Should().Equal(expected);
        _Ids(byMessageId).Should().Equal(expected);
    }

    [Fact]
    public async Task should_read_a_message_detail_by_its_object_id()
    {
        // given
        await using var app = await MessagingModuleTestHost.StartAsync(_time, AbortToken);
        var storage = app.Services.GetRequiredService<IDataStorage>();
        var row = await MessagingRows.ReceivedFailureAsync(storage, "order-9", cancellationToken: AbortToken);
        using var client = app.GetTestClient();

        // when
        var detail = await MessagingModuleTestHost.GetJsonAsync(
            client,
            $"{MessagingModuleTestHost.Api}/messages/received/node-a~primary~{row.StorageId:D}",
            AbortToken
        );
        using var otherNode = await client.GetAsync(
            new Uri(
                $"{MessagingModuleTestHost.Api}/messages/received/node-b~primary~{row.StorageId:D}",
                UriKind.Relative
            ),
            AbortToken
        );

        // then
        detail.GetProperty("row").GetProperty("messageId").GetString().Should().Be("order-9");
        detail.GetProperty("row").GetProperty("status").GetString().Should().Be("Failed");
        detail.GetProperty("row").GetProperty("consumer").GetString().Should().Be(MessagingRows.Consumer);
        otherNode.StatusCode.Should().Be(HttpStatusCode.NotFound, "this node answers only for its own ids");
    }

    [Fact]
    public async Task should_list_scheduled_deliveries_for_a_viewer_without_a_named_operator()
    {
        // given: no authentication signs every viewer in as the placeholder "anonymous", which may not operate
        await using var app = await MessagingModuleTestHost.StartAsync(_time, AbortToken);
        using var client = app.GetTestClient();

        // when
        var scheduled = await MessagingModuleTestHost.GetJsonAsync(
            client,
            MessagingModuleTestHost.Api + "/scheduled",
            AbortToken
        );

        // then
        scheduled.GetProperty("supported").GetBoolean().Should().BeTrue();
        scheduled.GetProperty("store").GetString().Should().Be("primary");
    }

    [Fact]
    public async Task should_clamp_int_min_value_page_to_the_first_page_when_listing_scheduled_deliveries()
    {
        // given: a store whose scheduled-delivery query records the requested 0-based page
        ScheduledDeliveryQuery? captured = null;
        var scheduledOps = Substitute.For<IScheduledDeliveryOperationsApi>();
        scheduledOps
            .QueryAsync(
                Arg.Any<ScheduledDeliveryQuery>(),
                Arg.Any<OperatorAuthorizationContext>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(call =>
            {
                captured = call.Arg<ScheduledDeliveryQuery>();

                return new ValueTask<IndexPage<ScheduledDeliveryView>>(
                    new IndexPage<ScheduledDeliveryView>([], 0, 20, 0)
                );
            });
        var storage = Substitute.For<IDataStorage>();
        storage.GetScheduledDeliveryOperationsApi().Returns(scheduledOps);
        await using var app = await MessagingModuleTestHost.StartAsync(_time, AbortToken, configure: services =>
            services.AddSingleton(
                new MessagingStores("node-a", [new("primary", storage, HoldsReceived: true)], TimeSpan.FromSeconds(5))
            )
        );
        using var client = app.GetTestClient();

        // when
        var response = await MessagingModuleTestHost.GetJsonAsync(
            client,
            $"{MessagingModuleTestHost.Api}/scheduled?page={int.MinValue}",
            AbortToken
        );

        // then
        response.GetProperty("supported").GetBoolean().Should().BeTrue();
        captured.Should().NotBeNull();
        captured!.CurrentPage.Should().Be(0);
    }

    [Fact]
    public async Task should_report_no_value_for_the_seconds_before_the_listener_started()
    {
        // given: a listener that no counter has reached yet
        await using var app = await MessagingModuleTestHost.StartAsync(_time, AbortToken, configure: services =>
            services.Replace(
                ServiceDescriptor.Singleton(_ => new MessagingMetricsEventListener(_time, subscribe: false))
            )
        );
        using var client = app.GetTestClient();

        // when
        var metrics = await MessagingModuleTestHost.GetJsonAsync(
            client,
            MessagingModuleTestHost.Api + "/metrics/realtime",
            AbortToken
        );

        // then
        var published = metrics.GetProperty("publishedPerSecond").EnumerateArray().ToArray();
        var consumed = metrics.GetProperty("consumedPerSecond").EnumerateArray().ToArray();
        metrics.GetProperty("seconds").GetArrayLength().Should().Be(MessagingMetricsEventListener.HistorySize);
        published.Should().HaveCount(MessagingMetricsEventListener.HistorySize);
        consumed.Should().HaveCount(MessagingMetricsEventListener.HistorySize);
        published.Should().AllSatisfy(value => value.ValueKind.Should().Be(JsonValueKind.Null));
        consumed.Should().AllSatisfy(value => value.ValueKind.Should().Be(JsonValueKind.Null));
    }

    [Fact]
    public async Task should_serve_what_a_failed_row_failed_with_and_no_reason_for_a_row_that_did_not_fail()
    {
        // given: a received row that failed with a stored exception, and one still waiting
        await using var app = await MessagingModuleTestHost.StartAsync(_time, AbortToken);
        var storage = app.Services.GetRequiredService<IDataStorage>();
        var failed = await storage.StoreReceivedMessageAsync(
            MessagingRows.Name,
            MessagingRows.Consumer,
            MessagingRows.Medium("order-1"),
            AbortToken
        );
        failed.ExceptionInfo =
            "TimeoutException: The consumer did not acknowledge within 30 s.\n   at Billing.ChargeConsumer.ConsumeAsync()";
        (await storage.ChangeReceiveStateAsync(failed, StatusName.Failed, cancellationToken: AbortToken))
            .Should()
            .BeTrue();
        var waiting = await storage.StoreReceivedMessageAsync(
            MessagingRows.Name,
            MessagingRows.Consumer,
            MessagingRows.Medium("order-2"),
            AbortToken
        );
        using var client = app.GetTestClient();

        // when
        var list = await MessagingModuleTestHost.GetJsonAsync(
            client,
            MessagingModuleTestHost.Api + "/received",
            AbortToken
        );
        var detail = await MessagingModuleTestHost.GetJsonAsync(
            client,
            $"{MessagingModuleTestHost.Api}/messages/received/node-a~primary~{failed.StorageId:D}",
            AbortToken
        );

        // then: the reason is the line that names the failure, without its stack, on the list row and the detail's row
        var rows = list.GetProperty("items").EnumerateArray().ToArray();
        _Row(rows, failed.StorageId)
            .GetProperty("reason")
            .GetString()
            .Should()
            .Be("TimeoutException: The consumer did not acknowledge within 30 s.");
        _Row(rows, waiting.StorageId).TryGetProperty("reason", out _).Should().BeFalse();
        detail
            .GetProperty("row")
            .GetProperty("reason")
            .GetString()
            .Should()
            .Be("TimeoutException: The consumer did not acknowledge within 30 s.");
    }

    [Fact]
    public async Task should_list_a_failed_row_without_a_reason_when_the_store_cannot_read_its_failure()
    {
        // given: a store that lists one failed row and fails the by-id read the reason comes from
        var row = new MessageView
        {
            StorageId = Guid.NewGuid(),
            MessageId = "order-1",
            Name = MessagingRows.Name,
            ConsumerIdentity = MessagingRows.Consumer,
            StatusName = StatusName.Failed,
            Added = _time.GetUtcNow(),
        };
        var monitoring = Substitute.For<IMonitoringApi>();
        monitoring
            .ListMessagesAsync(
                Arg.Any<MessageListQuery>(),
                Arg.Any<MessageListPosition?>(),
                Arg.Any<int>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(new MessageListPage { Items = [row] });
        monitoring
            .CountMessagesAsync(Arg.Any<MessageListQuery>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(new MessageCount(1, Capped: false));
        monitoring
            .GetReceivedMessagesAsync(Arg.Any<IReadOnlyList<Guid>>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("The by-id read is down."));
        var store = Substitute.For<IDataStorage>();
        store.GetMonitoringApi().Returns(monitoring);
        store
            .GetMessageChangeStartCursorAsync(Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("No change feed here."));
        await using var app = await MessagingModuleTestHost.StartAsync(_time, AbortToken, configure: services =>
            services.AddSingleton(
                new MessagingStores("node-a", [new("primary", store, HoldsReceived: true)], TimeSpan.FromSeconds(5))
            )
        );
        using var client = app.GetTestClient();

        // when
        var list = await MessagingModuleTestHost.GetJsonAsync(
            client,
            MessagingModuleTestHost.Api + "/received",
            AbortToken
        );

        // then: the reason is an extra, so its failed read costs the row only its reason
        var item = list.GetProperty("items").EnumerateArray().Should().ContainSingle().Subject;
        item.GetProperty("storageId").GetGuid().Should().Be(row.StorageId);
        item.TryGetProperty("reason", out _).Should().BeFalse();
        list.GetProperty("unavailable").GetArrayLength().Should().Be(0);
    }

    [Theory]
    [InlineData("TimeoutException: timed out\n   at Consumer.ConsumeAsync()", "TimeoutException: timed out")]
    [InlineData("### AggregateException:\nIOException: disk full\n###", "IOException: disk full")]
    [InlineData("\n  InvalidOperationException: late  \n", "InvalidOperationException: late")]
    [InlineData(
        "SubscriberExecutionFailedException: timed out\n   at Consumer.ConsumeAsync()\nTimeoutException: timed out\n   at Consumer.ConsumeAsync()",
        "TimeoutException: timed out"
    )]
    [InlineData(
        "SubscriberExecutionFailedException: first line\nsecond line of the same message\n   at Consumer.ConsumeAsync()",
        "SubscriberExecutionFailedException: first line"
    )]
    public void should_read_the_line_that_names_a_stored_failure(string stored, string expected)
    {
        MessagingViews.ReasonOf(StatusName.Failed, stored).Should().Be(expected);
    }

    [Fact]
    public void should_read_no_reason_for_a_row_that_is_not_failed_and_cut_a_long_one()
    {
        // a succeeded row may still hold an earlier attempt's text, and a list row carries a bounded line
        MessagingViews.ReasonOf(StatusName.Succeeded, "TimeoutException: timed out").Should().BeNull();
        MessagingViews.ReasonOf(StatusName.Failed, "   ").Should().BeNull();
        MessagingViews
            .ReasonOf(StatusName.Failed, new string('x', MessagingViews.MaxReasonLength + 50))
            .Should()
            .HaveLength(MessagingViews.MaxReasonLength);
    }

    [Fact]
    public void should_read_a_circuit_key_as_its_consumer_and_lane_and_keep_another_shape_whole()
    {
        MessagingViews.ReadCircuitKey("0:billing.charge").Should().Be(("billing.charge", MessageLane.Bus));
        MessagingViews.ReadCircuitKey("1:orders:billing").Should().Be(("orders:billing", MessageLane.Queue));
        MessagingViews.ReadCircuitKey("billing.charge").Should().Be(("billing.charge", (MessageLane?)null));
        MessagingViews.ReadCircuitKey("9:billing.charge").Should().Be(("9:billing.charge", (MessageLane?)null));
    }

    private static JsonElement _Row(JsonElement[] rows, Guid storageId) =>
        rows.Should().ContainSingle(row => row.GetProperty("storageId").GetGuid() == storageId).Subject;

    private static IEnumerable<string?> _Ids(JsonElement resolved) =>
        resolved
            .GetProperty("modules")
            .EnumerateArray()
            .Where(static module =>
                string.Equals(module.GetProperty("id").GetString(), "messaging", StringComparison.Ordinal)
            )
            .SelectMany(static module => module.GetProperty("items").EnumerateArray())
            .Select(static item => item.GetProperty("target").GetProperty("id").GetString());
}
