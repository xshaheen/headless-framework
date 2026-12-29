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
/// A chunk whose module throws may already have changed rows, so the shell records the attempt before the error
/// propagates.
/// </summary>
public sealed class OperationFailureLogTests : TestBase
{
    private const string _Operator = "Bearer diag-operator";
    private const string _Reason = "incident 42";

    private readonly FakeTimeProvider _time = ShellTestHost.NewTime();
    private readonly FakeRunStore _store = new();
    private readonly RecordingOperatorLog _log = new();

    [Fact]
    public async Task should_log_the_chunk_as_failed_with_its_start_cursor_when_the_module_throws_while_running_it()
    {
        _store.SeedFailed(700);
        await using var app = await CommandTestHost.StartAsync(
            new CommandTestHostOptions
            {
                Store = _store,
                Time = _time,
                Log = _log,
            },
            AbortToken
        );
        using var client = ShellTestHost.Client(app);
        var cookie = await ShellTestHost.SignInAsync(client, _Operator, AbortToken);
        var scope = await _ConfirmAsync(client, cookie);
        var token = scope.GetProperty("token").GetString();
        var typedCount = scope.GetProperty("count").GetInt64();

        string? cursor;

        using (
            var first = await PostAsync(
                client,
                $"{Base}/{FakeCommandModule.Requeue}/chunks",
                new
                {
                    token,
                    confirmed = true,
                    typedCount,
                },
                cookie,
                AbortToken
            )
        )
        {
            first.StatusCode.Should().Be(HttpStatusCode.OK);
            cursor = (await ReadAsync(first, AbortToken)).GetProperty("nextCursor").GetString();
        }

        cursor.Should().NotBeNullOrEmpty();
        Module(app).ChunkFailure = new InvalidOperationException("The run store went away mid-chunk.");

        var chunk = async () =>
        {
            using var response = await PostAsync(
                client,
                $"{Base}/{FakeCommandModule.Requeue}/chunks",
                new
                {
                    token,
                    confirmed = true,
                    typedCount,
                    cursor,
                },
                cookie,
                AbortToken
            );

            return response.StatusCode;
        };

        // The test server rethrows an unhandled endpoint error to the caller instead of answering 500.
        await chunk.Should().ThrowAsync<InvalidOperationException>().WithMessage("The run store went away mid-chunk.");
        Module(app).Chunks.Should().HaveCount(2);
        var entry = _log
            .Entries.Where(static e => e.Action == OperatorLogAction.OperationChunk)
            .Should()
            .HaveCount(2)
            .And.Subject.Last();
        entry.Failed.Should().Be(500);
        entry.Done.Should().Be(0);
        entry.Cursor.Should().Be(cursor);
        entry.Reason.Should().Be(_Reason);
        entry.OperationId.Should().Be(scope.GetProperty("operationId").GetString());
    }

    [Fact]
    public async Task should_propagate_chunk_exception_and_log_sink_failure_when_both_fail()
    {
        _store.SeedFailed(3);
        using var capture = new RecordingLoggerProvider();
        var failingSink = new ThrowingOperatorLog(new IOException("Audit store failed during chunk."));
        await using var app = await CommandTestHost.StartAsync(
            new CommandTestHostOptions
            {
                Store = _store,
                Time = _time,
                Log = _log,
                ConfigureServices = services =>
                {
                    services.AddSingleton<ILoggerProvider>(capture);
                    services.Insert(0, ServiceDescriptor.Singleton<IDashboardOperatorLog>(failingSink));
                },
            },
            AbortToken
        );
        using var client = ShellTestHost.Client(app);
        var cookie = await ShellTestHost.SignInAsync(client, _Operator, AbortToken);
        var scope = await _ConfirmAsync(client, cookie);
        failingSink.Armed = true;
        Module(app).ChunkFailure = new InvalidOperationException("Chunk store failed.");

        var chunk = async () =>
        {
            using var response = await PostAsync(
                client,
                $"{Base}/{FakeCommandModule.Requeue}/chunks",
                new
                {
                    token = scope.GetProperty("token").GetString(),
                    confirmed = true,
                    typedCount = scope.GetProperty("count").GetInt64(),
                },
                cookie,
                AbortToken
            );

            return response.StatusCode;
        };

        await chunk.Should().ThrowAsync<InvalidOperationException>().WithMessage("Chunk store failed.");
        _log.Entries.Should()
            .ContainSingle(static e => e.Action == OperatorLogAction.OperationChunk && e.Failed == 500);
        capture
            .Entries.Should()
            .Contain(static entry =>
                entry.Level >= LogLevel.Warning
                && entry.Exception != null
                && entry.Exception.GetType() == typeof(IOException)
                && string.Equals(entry.Exception.Message, "Audit store failed during chunk.", StringComparison.Ordinal)
            );
    }

    [Fact]
    public async Task should_answer_the_peer_failure_and_log_sink_failure_when_both_fail()
    {
        _store.SeedFailed(3);
        using var capture = new RecordingLoggerProvider();
        var failingSink = new ThrowingOperatorLog(new IOException("Audit store failed during chunk."));
        await using var app = await CommandTestHost.StartAsync(
            new CommandTestHostOptions
            {
                Store = _store,
                Time = _time,
                Log = _log,
                ConfigureServices = services =>
                {
                    services.AddSingleton<ILoggerProvider>(capture);
                    services.Insert(0, ServiceDescriptor.Singleton<IDashboardOperatorLog>(failingSink));
                },
            },
            AbortToken
        );
        using var client = ShellTestHost.Client(app);
        var cookie = await ShellTestHost.SignInAsync(client, _Operator, AbortToken);
        var scope = await _ConfirmAsync(client, cookie);
        failingSink.Armed = true;
        Module(app).ChunkFailure = new PeerUnavailableException(
            "Node node-b is not answering",
            PeerState.NotAnswering,
            isPreMutationRefusal: false
        );

        using var response = await PostAsync(
            client,
            $"{Base}/{FakeCommandModule.Requeue}/chunks",
            new
            {
                token = scope.GetProperty("token").GetString(),
                confirmed = true,
                typedCount = scope.GetProperty("count").GetInt64(),
            },
            cookie,
            AbortToken
        );

        response.StatusCode.Should().Be(HttpStatusCode.BadGateway);
        response.Headers.GetValues(ForwardingProtocol.NodeStateHeader).Should().Equal("not-answering");
        (await ReadAsync(response, AbortToken))
            .GetProperty("detail")
            .GetString()
            .Should()
            .Be("Node node-b is not answering");
        _log.Entries.Should()
            .ContainSingle(static e => e.Action == OperatorLogAction.OperationChunk && e.Failed == 500);
        capture
            .Entries.Should()
            .Contain(static entry =>
                entry.Level >= LogLevel.Warning
                && entry.Exception != null
                && entry.Exception.GetType() == typeof(IOException)
                && string.Equals(entry.Exception.Message, "Audit store failed during chunk.", StringComparison.Ordinal)
            );
    }

    [Fact]
    public async Task should_not_log_a_failed_chunk_when_payload_check_throws_before_the_runner_starts()
    {
        _store.SeedFailed(3);
        var armed = false;
        var payloadChecks = 0;
        await using var app = await CommandTestHost.StartAsync(
            new CommandTestHostOptions
            {
                Store = _store,
                Time = _time,
                Log = _log,
                ConfigureServices = services =>
                {
                    services
                        .AddAuthorizationBuilder()
                        .AddPolicy("DiagPayloadPolicy", policy =>
                            policy.RequireAssertion(_ =>
                            {
                                // The route filter and command resolution evaluate the module's policies first;
                                // fail on the chunk's payload check right before RunChunkAsync runs.
                                if (armed && Interlocked.Increment(ref payloadChecks) >= 4)
                                {
                                    throw new InvalidOperationException("Payload policy store unavailable.");
                                }

                                return true;
                            })
                        );
                    services.Configure<FakeCommandModuleOptions>(module => module.PayloadPolicy = "DiagPayloadPolicy");
                },
            },
            AbortToken
        );
        using var client = ShellTestHost.Client(app);
        var cookie = await ShellTestHost.SignInAsync(client, _Operator, AbortToken);
        var scope = await _ConfirmAsync(client, cookie);
        armed = true;

        var chunk = async () =>
        {
            using var response = await PostAsync(
                client,
                $"{Base}/{FakeCommandModule.Requeue}/chunks",
                new
                {
                    token = scope.GetProperty("token").GetString(),
                    confirmed = true,
                    typedCount = scope.GetProperty("count").GetInt64(),
                },
                cookie,
                AbortToken
            );

            return response.StatusCode;
        };

        await chunk.Should().ThrowAsync<InvalidOperationException>().WithMessage("Payload policy store unavailable.");
        Module(app).Chunks.Should().BeEmpty();
        _log.Entries.Should().NotContain(static e => e.Action == OperatorLogAction.OperationChunk);
    }

    private sealed class ThrowingOperatorLog(Exception failure) : IDashboardOperatorLog
    {
        public bool Armed { get; set; }

        public ValueTask WriteAsync(OperatorLogEntry entry, CancellationToken cancellationToken) =>
            Armed ? ValueTask.FromException(failure) : ValueTask.CompletedTask;
    }

    private async Task<JsonElement> _ConfirmAsync(HttpClient client, string cookie)
    {
        using var response = await PostAsync(
            client,
            $"{Base}/{FakeCommandModule.Requeue}/confirm",
            new { filter = new { queue = "default" }, reason = _Reason },
            cookie,
            AbortToken
        );
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        return await ReadAsync(response, AbortToken);
    }
}
