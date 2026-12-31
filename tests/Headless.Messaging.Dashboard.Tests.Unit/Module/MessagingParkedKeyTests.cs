// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using System.Text.Json;
using Headless.Dashboard;
using Headless.Messaging;
using Headless.Messaging.Dashboard;
using Headless.Messaging.Persistence;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace Tests.Module;

/// <summary>The parked keys an operator lists and resolves from the dashboard.</summary>
public sealed class MessagingParkedKeyTests : TestBase
{
    private const string _Commands = MessagingCommandHost.Commands;
    private const string _Parked = "/headless/api/messaging/received/parked";

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 11, 8, 12, 0, 0, TimeSpan.Zero));
    private readonly RecordingOperatorLog _log = new();

    [Fact]
    public async Task should_list_the_message_that_parks_a_key_and_mark_it_in_the_received_list()
    {
        // given: a parked key with one message waiting, and a failure that parks nothing
        await using var app = await MessagingCommandHost.StartAsync(_time, _log, AbortToken);
        var storage = app.Services.GetRequiredService<IDataStorage>();
        var (failed, _) = await MessagingCommandHost.InboxParkedAsync(storage, "order-1", AbortToken);
        await MessagingCommandHost.InboxFailureAsync(storage, "order-2", AbortToken);
        using var client = MessagingCommandHost.Client(app);
        var cookie = await MessagingCommandHost.SignInAsync(client, "viewer", AbortToken);

        // when
        var parked = await _GetAsync(client, _Parked, cookie);
        var other = await _GetAsync(client, _Parked + "?consumer=billing.refund-consumer", cookie);
        var received = await _GetAsync(client, "/headless/api/messaging/received", cookie);

        // then
        parked.GetProperty("supported").GetBoolean().Should().BeTrue();
        parked.GetProperty("totalCount").GetInt64().Should().Be(1);
        var row = parked.GetProperty("items").EnumerateArray().Should().ContainSingle().Subject;
        row.GetProperty("id").GetString().Should().Be(_ReceivedId(failed));
        row.GetProperty("messageId").GetString().Should().Be("order-1");
        row.GetProperty("name").GetString().Should().Be(MessagingRows.Name);
        row.GetProperty("consumer").GetString().Should().Be(MessagingRows.Consumer);
        row.GetProperty("status").GetString().Should().Be("Failed");
        row.GetProperty("failedAt").GetDateTimeOffset().Should().Be(_time.GetUtcNow());
        row.GetProperty("parkedMessages").GetInt64().Should().Be(1);
        other.GetProperty("totalCount").GetInt64().Should().Be(0);
        received
            .GetProperty("items")
            .EnumerateArray()
            .Where(static item => item.GetProperty("parksKey").GetBoolean())
            .Should()
            .ContainSingle()
            .Which.GetProperty("messageId")
            .GetString()
            .Should()
            .Be("order-1");
    }

    [Fact]
    public async Task should_say_why_when_the_store_cannot_list_parked_keys()
    {
        // given
        var storage = Substitute.For<IDataStorage>();
        storage.GetInboxOperationsApi().Throws(new NotSupportedException("No inbox operations."));
        await using var app = await MessagingModuleTestHost.StartAsync(_time, AbortToken, configure: services =>
            services.AddSingleton(
                new MessagingStores("node-a", [new("primary", storage, HoldsReceived: true)], TimeSpan.FromSeconds(5))
            )
        );
        using var client = app.GetTestClient();

        // when
        var parked = await MessagingModuleTestHost.GetJsonAsync(
            client,
            MessagingModuleTestHost.Api + "/received/parked",
            AbortToken
        );

        // then
        parked.GetProperty("supported").GetBoolean().Should().BeFalse();
        parked.GetProperty("reason").GetString().Should().Be("No inbox operations.");
        parked.GetProperty("items").GetArrayLength().Should().Be(0);
    }

    [Fact]
    public async Task should_release_the_key_and_keep_the_failed_message_when_it_is_discarded()
    {
        // given
        await using var app = await MessagingCommandHost.StartAsync(_time, _log, AbortToken);
        var storage = app.Services.GetRequiredService<IDataStorage>();
        var (failed, waiting) = await MessagingCommandHost.InboxParkedAsync(storage, "order-1", AbortToken);
        using var client = MessagingCommandHost.Client(app);
        var cookie = await MessagingCommandHost.SignInAsync(client, "ops", AbortToken);
        (await storage.GetSequenceBlockAsync(waiting, AbortToken))!.Value.IsParked.Should().BeTrue();

        // when
        using var unconfirmed = await _RunAsync(client, MessagingCommands.DiscardId, failed, cookie, confirmed: false);
        var afterUnconfirmed = await storage.GetSequenceBlockAsync(waiting, AbortToken);
        using var discard = await _RunAsync(client, MessagingCommands.DiscardId, failed, cookie);

        // then
        unconfirmed.IsSuccessStatusCode.Should().BeFalse("Discard asks first");
        afterUnconfirmed.Should().NotBeNull();
        discard.StatusCode.Should().Be(HttpStatusCode.OK);
        (await storage.GetSequenceBlockAsync(waiting, AbortToken)).Should().BeNull();
        (await _GetAsync(client, _Parked, cookie)).GetProperty("totalCount").GetInt64().Should().Be(0);
        var kept = await storage.GetMonitoringApi().GetReceivedMessageAsync(failed.StorageId, AbortToken);
        kept!.StatusName.Should().Be(StatusName.Failed);
    }

    [Fact]
    public async Task should_replay_the_message_that_parks_a_key_when_it_is_re_executed()
    {
        // given
        await using var app = await MessagingCommandHost.StartAsync(_time, _log, AbortToken);
        var storage = app.Services.GetRequiredService<IDataStorage>();
        var (failed, waiting) = await MessagingCommandHost.InboxParkedAsync(storage, "order-1", AbortToken);
        using var client = MessagingCommandHost.Client(app);
        var cookie = await MessagingCommandHost.SignInAsync(client, "ops", AbortToken);

        // when
        using var reExecute = await _RunAsync(client, MessagingCommands.ReExecuteId, failed, cookie);

        // then: the replay stands in for the failed message, so the later one still waits
        reExecute.StatusCode.Should().Be(HttpStatusCode.OK);
        (await _GetAsync(client, _Parked, cookie)).GetProperty("totalCount").GetInt64().Should().Be(0);
        (await storage.GetSequenceBlockAsync(waiting, AbortToken)).Should().NotBeNull();
    }

    [Theory]
    [InlineData(MessagingCommands.PurgeId, true, MessagingCommands.KeyParked)]
    [InlineData(MessagingCommands.DiscardId, false, MessagingCommands.ParksNoKey)]
    public async Task should_refuse_with_a_reason_when_the_key_state_does_not_fit_the_command(
        string command,
        bool parks,
        string reason
    )
    {
        // given
        await using var app = await MessagingCommandHost.StartAsync(_time, _log, AbortToken);
        var storage = app.Services.GetRequiredService<IDataStorage>();
        var row = parks
            ? (await MessagingCommandHost.InboxParkedAsync(storage, "order-1", AbortToken)).Failed
            : await MessagingCommandHost.InboxFailureAsync(storage, "order-1", AbortToken);
        using var client = MessagingCommandHost.Client(app);
        var cookie = await MessagingCommandHost.SignInAsync(client, "ops", AbortToken);

        // when
        var allowed = await _GetAsync(
            client,
            $"{_Commands}/allowed?kind=received&id={Uri.EscapeDataString(_ReceivedId(row))}",
            cookie
        );
        using var run = await _RunAsync(client, command, row, cookie);

        // then
        allowed
            .GetProperty("objects")[0]
            .GetProperty("commands")
            .EnumerateArray()
            .Single(answer => string.Equals(answer.GetProperty("id").GetString(), command, StringComparison.Ordinal))
            .GetProperty("disabledReason")
            .GetString()
            .Should()
            .Be(reason);
        run.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await MessagingCommandHost.ReadAsync(run, AbortToken)).GetProperty("detail").GetString().Should().Be(reason);
        (await storage.GetMonitoringApi().GetReceivedMessageAsync(row.StorageId, AbortToken)).Should().NotBeNull();
    }

    [Fact]
    public async Task should_offer_only_discard_on_a_replay_that_lost_its_consumer()
    {
        // given: a replay of a parked message that a host without its consumer put aside
        await using var app = await MessagingCommandHost.StartAsync(_time, _log, AbortToken);
        var storage = app.Services.GetRequiredService<IDataStorage>();
        var (failed, waiting) = await MessagingCommandHost.InboxParkedAsync(storage, "order-1", AbortToken);
        using var client = MessagingCommandHost.Client(app);
        var cookie = await MessagingCommandHost.SignInAsync(client, "ops", AbortToken);
        using var reExecute = await _RunAsync(client, MessagingCommands.ReExecuteId, failed, cookie);
        reExecute.StatusCode.Should().Be(HttpStatusCode.OK);
        var replay = (await storage.GetReceivedMessagesOfNeedRetryAsync(failed.Lane, null, AbortToken)).Single(row =>
            row.InboxKey is { Generation: > 0 }
        );
        (await storage.DeferReceivedInboxOrphanAsync(replay, AbortToken)).Should().BeTrue();

        // when
        var listed = await _GetAsync(client, _Parked, cookie);
        using var again = await _RunAsync(client, MessagingCommands.ReExecuteId, replay, cookie);
        using var discard = await _RunAsync(client, MessagingCommands.DiscardId, replay, cookie);

        // then: the refusal names the way out, and that way works
        listed.GetProperty("items")[0].GetProperty("id").GetString().Should().Be(_ReceivedId(replay));
        again.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await MessagingCommandHost.ReadAsync(again, AbortToken))
            .GetProperty("detail")
            .GetString()
            .Should()
            .Be(MessagingCommands.ReplayLostConsumer);
        discard.StatusCode.Should().Be(HttpStatusCode.OK);
        (await storage.GetSequenceBlockAsync(waiting, AbortToken)).Should().BeNull();
    }

    [Fact]
    public async Task should_not_let_a_viewer_discard()
    {
        // given
        await using var app = await MessagingCommandHost.StartAsync(_time, _log, AbortToken);
        var storage = app.Services.GetRequiredService<IDataStorage>();
        var (failed, waiting) = await MessagingCommandHost.InboxParkedAsync(storage, "order-1", AbortToken);
        using var client = MessagingCommandHost.Client(app);
        var cookie = await MessagingCommandHost.SignInAsync(client, "viewer", AbortToken);

        // when
        using var discard = await _RunAsync(client, MessagingCommands.DiscardId, failed, cookie);

        // then
        discard.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await storage.GetSequenceBlockAsync(waiting, AbortToken))!.Value.IsParked.Should().BeTrue();
        _log.Entries.Should().BeEmpty();
    }

    private static string _ReceivedId(MediumMessage row) => $"node-a~primary~{row.StorageId:D}";

    private static Task<HttpResponseMessage> _RunAsync(
        HttpClient client,
        string command,
        MediumMessage row,
        string cookie,
        bool confirmed = true
    ) =>
        MessagingCommandHost.PostAsync(
            client,
            $"{_Commands}/{command}",
            new { ids = new[] { _ReceivedId(row) }, confirmed },
            cookie,
            AbortToken
        );

    private static async Task<JsonElement> _GetAsync(HttpClient client, string path, string cookie)
    {
        using var response = await MessagingCommandHost.GetAsync(client, path, cookie, AbortToken);
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        return await MessagingCommandHost.ReadAsync(response, AbortToken);
    }
}
