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
}
