// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using Headless.Dashboard;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Tests.Authentication;
using static Tests.Commands.CommandTestHost;

namespace Tests.Commands;

/// <summary>
/// The operator log: the default sink writes each entry as one structured <c>ILogger</c> event, and every registered
/// sink receives every entry.
/// </summary>
public sealed class OperatorLogTests : TestBase
{
    private readonly FakeTimeProvider _time = ShellTestHost.NewTime();

    [Fact]
    public async Task should_write_one_structured_information_event_per_entry_with_every_field()
    {
        using var capture = new RecordingLoggerProvider();
        using var factory = Microsoft.Extensions.Logging.LoggerFactory.Create(builder => builder.AddProvider(capture));
        var sink = new LoggerOperatorLog(factory);

        await sink.WriteAsync(
            new OperatorLogEntry
            {
                Timestamp = _time.GetUtcNow(),
                Actor = "alice",
                Channel = DashboardChannels.Api,
                Module = "diag",
                CommandId = "diag.requeue",
                Action = OperatorLogAction.OperationChunk,
                Ids = ["run-1", "run-2"],
                Scope = """{"queue":"default"}""",
                Count = 2,
                Reason = "incident 42",
                Done = 1,
                Skipped = 1,
                OperationId = "op-1",
                Cursor = "run-0500",
            },
            AbortToken
        );

        var record = capture.Entries.Should().ContainSingle().Which;
        record.Category.Should().Be(LoggerOperatorLog.Category);
        record.Level.Should().Be(LogLevel.Information);
        record.EventId.Name.Should().Be("DashboardOperatorAction");
        record["Actor"].Should().Be("alice");
        record["Channel"].Should().Be(DashboardChannels.Api);
        record["Action"].Should().Be(OperatorLogAction.OperationChunk);
        record["CommandId"].Should().Be("diag.requeue");
        record["ModuleId"].Should().Be("diag");
        record["Count"].Should().Be(2L);
        record["Done"].Should().Be(1L);
        record["Skipped"].Should().Be(1L);
        record["Failed"].Should().Be(0L);
        record["Reason"].Should().Be("incident 42");
        record["OperationId"].Should().Be("op-1");
        record["Ids"].Should().BeEquivalentTo(new[] { "run-1", "run-2" });
        record["Scope"].Should().Be("""{"queue":"default"}""");
        record["Cursor"].Should().Be("run-0500");
        record.Message.Should().Contain("alice").And.Contain("diag.requeue");
    }

    [Fact]
    public async Task should_send_every_entry_to_the_default_logger_sink_and_to_each_host_sink()
    {
        var store = new FakeRunStore();
        store.SeedFailed(3);
        var hostSink = new RecordingOperatorLog();
        using var capture = new RecordingLoggerProvider();
        await using var app = await CommandTestHost.StartAsync(
            new CommandTestHostOptions
            {
                Store = store,
                Time = _time,
                Log = hostSink,
                ConfigureServices = services => services.AddSingleton<ILoggerProvider>(capture),
            },
            AbortToken
        );
        using var client = ShellTestHost.Client(app);
        var cookie = await ShellTestHost.SignInAsync(client, "Bearer diag-operator", AbortToken);

        using var response = await PostAsync(
            client,
            $"{Base}/{FakeCommandModule.Requeue}",
            new
            {
                ids = new[] { "run-000001" },
                reason = "retry",
                confirmed = true,
            },
            cookie,
            AbortToken
        );

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        hostSink.Entries.Should().ContainSingle().Which.CommandId.Should().Be(FakeCommandModule.Requeue);
        var record = capture
            .Entries.Where(static r => string.Equals(r.Category, LoggerOperatorLog.Category, StringComparison.Ordinal))
            .Should()
            .ContainSingle()
            .Which;
        record["Action"].Should().Be(OperatorLogAction.Run);
        record["Actor"].Should().Be("diag-operator");
        record["Channel"].Should().Be(DashboardChannels.Ui);
    }

    [Fact]
    public async Task should_deliver_entry_to_every_sink_and_throw_the_failure_when_one_sink_throws()
    {
        var store = new FakeRunStore();
        store.SeedFailed(2);
        var afterSink = new RecordingOperatorLog();
        var failingSink = new ThrowingOperatorLog(new IOException("Audit table unavailable."));
        await using var app = await CommandTestHost.StartAsync(
            new CommandTestHostOptions
            {
                Store = store,
                Time = _time,
                Log = afterSink,
                ConfigureServices = services =>
                {
                    // Place the failing sink before the recording sink and the default logger sink.
                    services.Insert(0, ServiceDescriptor.Singleton<IDashboardOperatorLog>(failingSink));
                },
            },
            AbortToken
        );
        using var client = ShellTestHost.Client(app);
        var cookie = await ShellTestHost.SignInAsync(client, "Bearer diag-operator", AbortToken);

        var act = async () =>
        {
            using var response = await PostAsync(
                client,
                $"{Base}/{FakeCommandModule.Requeue}",
                new
                {
                    ids = new[] { "run-000001" },
                    reason = "retry",
                    confirmed = true,
                },
                cookie,
                AbortToken
            );

            return response.StatusCode;
        };

        await act.Should().ThrowAsync<IOException>().WithMessage("Audit table unavailable.");
        afterSink.Entries.Should().ContainSingle().Which.CommandId.Should().Be(FakeCommandModule.Requeue);
    }

    [Fact]
    public async Task should_deliver_entry_to_every_sink_and_throw_aggregate_when_multiple_sinks_throw()
    {
        var store = new FakeRunStore();
        store.SeedFailed(2);
        var middleSink = new RecordingOperatorLog();
        var firstFailure = new IOException("First sink failed.");
        var secondFailure = new InvalidOperationException("Second sink failed.");
        await using var app = await CommandTestHost.StartAsync(
            new CommandTestHostOptions
            {
                Store = store,
                Time = _time,
                Log = middleSink,
                ConfigureServices = services =>
                {
                    services.Insert(
                        0,
                        ServiceDescriptor.Singleton<IDashboardOperatorLog>(new ThrowingOperatorLog(firstFailure))
                    );
                    services.AddSingleton<IDashboardOperatorLog>(new ThrowingOperatorLog(secondFailure));
                },
            },
            AbortToken
        );
        using var client = ShellTestHost.Client(app);
        var cookie = await ShellTestHost.SignInAsync(client, "Bearer diag-operator", AbortToken);

        var act = async () =>
        {
            using var response = await PostAsync(
                client,
                $"{Base}/{FakeCommandModule.Requeue}",
                new
                {
                    ids = new[] { "run-000001" },
                    reason = "retry",
                    confirmed = true,
                },
                cookie,
                AbortToken
            );

            return response.StatusCode;
        };

        var thrown = await act.Should().ThrowAsync<AggregateException>();
        thrown.Which.InnerExceptions.Should().Equal(firstFailure, secondFailure);
        middleSink.Entries.Should().ContainSingle().Which.CommandId.Should().Be(FakeCommandModule.Requeue);
    }

    [Fact]
    public async Task should_propagate_command_exception_and_log_sink_failure_when_both_fail()
    {
        var store = new FakeRunStore();
        store.SeedFailed(2);
        var afterSink = new RecordingOperatorLog();
        using var capture = new RecordingLoggerProvider();
        await using var app = await CommandTestHost.StartAsync(
            new CommandTestHostOptions
            {
                Store = store,
                Time = _time,
                Log = afterSink,
                ConfigureServices = services =>
                {
                    services.AddSingleton<ILoggerProvider>(capture);
                    services.Insert(
                        0,
                        ServiceDescriptor.Singleton<IDashboardOperatorLog>(
                            new ThrowingOperatorLog(new IOException("Audit store also down."))
                        )
                    );
                },
            },
            AbortToken
        );
        Module(app).ExecuteFailure = new InvalidOperationException("Primary command failed.");
        using var client = ShellTestHost.Client(app);
        var cookie = await ShellTestHost.SignInAsync(client, "Bearer diag-operator", AbortToken);

        var act = async () =>
        {
            using var response = await PostAsync(
                client,
                $"{Base}/{FakeCommandModule.Requeue}",
                new
                {
                    ids = new[] { "run-000001" },
                    reason = "retry",
                    confirmed = true,
                },
                cookie,
                AbortToken
            );

            return response.StatusCode;
        };

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("Primary command failed.");
        afterSink.Entries.Should().ContainSingle().Which.Failed.Should().Be(1);
        capture
            .Entries.Should()
            .Contain(static entry =>
                entry.Level >= LogLevel.Warning
                && entry.Exception != null
                && entry.Exception.GetType() == typeof(IOException)
                && string.Equals(entry.Exception.Message, "Audit store also down.", StringComparison.Ordinal)
            );
    }

    [Fact]
    public async Task should_cap_logged_ids_with_total_in_logger_sink_while_keeping_full_list_for_custom_sinks()
    {
        var store = new FakeRunStore();
        store.SeedFailed(60);
        var hostSink = new RecordingOperatorLog();
        using var capture = new RecordingLoggerProvider();
        await using var app = await CommandTestHost.StartAsync(
            new CommandTestHostOptions
            {
                Store = store,
                Time = _time,
                Log = hostSink,
                ConfigureServices = services => services.AddSingleton<ILoggerProvider>(capture),
            },
            AbortToken
        );
        using var client = ShellTestHost.Client(app);
        var cookie = await ShellTestHost.SignInAsync(client, "Bearer diag-operator", AbortToken);
        var ids = Enumerable.Range(1, 60).Select(static i => $"run-{i:D6}").ToArray();

        using var response = await PostAsync(
            client,
            $"{Base}/{FakeCommandModule.Requeue}",
            new
            {
                ids,
                reason = "bulk retry",
                confirmed = true,
            },
            cookie,
            AbortToken
        );

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        hostSink.Entries.Should().ContainSingle().Which.Ids.Should().HaveCount(60);
        var record = capture
            .Entries.Where(static r => string.Equals(r.Category, LoggerOperatorLog.Category, StringComparison.Ordinal))
            .Should()
            .ContainSingle()
            .Which;
        var loggedIds = record["Ids"].Should().BeAssignableTo<IReadOnlyList<string>>().Subject;
        loggedIds.Count.Should().Be(20);
        loggedIds.Should().Equal(ids.Take(20));
        record["IdCount"].Should().Be(60);
    }

    [Theory]
    [InlineData(20, 20)]
    [InlineData(21, 20)]
    public async Task should_log_all_20_ids_at_limit_and_cap_21_ids_to_20(int totalCount, int expectedLoggedCount)
    {
        using var capture = new RecordingLoggerProvider();
        using var factory = Microsoft.Extensions.Logging.LoggerFactory.Create(builder => builder.AddProvider(capture));
        var sink = new LoggerOperatorLog(factory);
        var ids = Enumerable.Range(1, totalCount).Select(static i => $"run-{i:D6}").ToArray();

        await sink.WriteAsync(
            new OperatorLogEntry
            {
                Timestamp = _time.GetUtcNow(),
                Actor = "alice",
                Channel = DashboardChannels.Api,
                Module = "diag",
                CommandId = "diag.requeue",
                Action = OperatorLogAction.Run,
                Ids = ids,
                Count = totalCount,
                Done = totalCount,
            },
            AbortToken
        );

        var record = capture.Entries.Should().ContainSingle().Which;
        var loggedIds = record["Ids"].Should().BeAssignableTo<IReadOnlyList<string>>().Subject;
        loggedIds.Count.Should().Be(expectedLoggedCount);
        loggedIds.Should().Equal(ids.Take(expectedLoggedCount));
        record["IdCount"].Should().Be(totalCount);

        if (totalCount > expectedLoggedCount)
        {
            record.Message.Should().NotContain(ids[^1]);
        }
        else
        {
            record.Message.Should().Contain(ids[^1]);
        }
    }

    [Fact]
    public async Task should_escape_line_breaks_and_control_characters_in_reason_and_cursor_when_logging()
    {
        using var capture = new RecordingLoggerProvider();
        using var factory = Microsoft.Extensions.Logging.LoggerFactory.Create(builder => builder.AddProvider(capture));
        var sink = new LoggerOperatorLog(factory);

        await sink.WriteAsync(
            new OperatorLogEntry
            {
                Timestamp = _time.GetUtcNow(),
                Actor = "alice",
                Channel = DashboardChannels.Api,
                Module = "diag",
                CommandId = "diag.requeue",
                Action = OperatorLogAction.OperationChunk,
                Ids = ["run-1"],
                Count = 1,
                Reason = "line1\r\nline2\t\0\u001b[31m",
                Cursor = "cur\n1\r2\u20283\u20294",
            },
            AbortToken
        );

        var record = capture.Entries.Should().ContainSingle().Which;
        record["Reason"].Should().Be(@"line1\r\nline2\t\u0000\u001B[31m");
        record["Cursor"].Should().Be(@"cur\n1\r2\u20283\u20294");
        record.Message.Should().NotContain("\r").And.NotContain("\n").And.NotContain("\0").And.NotContain("\u001b");
    }

    private sealed class ThrowingOperatorLog(Exception failure) : IDashboardOperatorLog
    {
        public ValueTask WriteAsync(OperatorLogEntry entry, CancellationToken cancellationToken) =>
            ValueTask.FromException(failure);
    }
}
