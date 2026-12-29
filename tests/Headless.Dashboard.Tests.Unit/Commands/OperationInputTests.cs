// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using System.Text;
using Headless.Dashboard;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Time.Testing;
using Tests.Authentication;
using static Tests.Commands.CommandTestHost;

namespace Tests.Commands;

/// <summary>
/// A runner refuses a filter, mark, or cursor it does not accept with an <see cref="ArgumentException"/>; the shell
/// answers that as the operator's bad input, not as a server failure.
/// </summary>
public sealed class OperationInputTests : TestBase
{
    private const string _Operator = "Bearer diag-operator";
    private const string _Reason = "incident 42";

    private readonly FakeTimeProvider _time = ShellTestHost.NewTime();
    private readonly FakeRunStore _store = new();
    private readonly RecordingOperatorLog _log = new();

    [Fact]
    public async Task should_answer_400_on_the_filter_without_logging_when_the_runner_refuses_the_filter()
    {
        _store.SeedFailed(3);
        await using var app = await _StartAsync();
        using var client = ShellTestHost.Client(app);
        var cookie = await ShellTestHost.SignInAsync(client, _Operator, AbortToken);
#pragma warning disable MA0015 // False positive: the exception stands in for one a runner throws, naming the runner's own parameter.
        Module(app).PrepareFailure = new ArgumentException("The filter names an unknown store 'nowhere'.", "filter");
#pragma warning restore MA0015

        using var response = await PostAsync(
            client,
            $"{Base}/{FakeCommandModule.Requeue}/confirm",
            new { filter = new { queue = "default" }, reason = _Reason },
            cookie,
            AbortToken
        );

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var problem = await ReadAsync(response, AbortToken);
        problem
            .GetProperty("errors")
            .GetProperty("filter")[0]
            .GetString()
            .Should()
            .Be("The filter names an unknown store 'nowhere'.");
        problem.GetProperty("rules").GetProperty("filter").GetString().Should().Be("invalid");
        _log.Entries.Should().NotContain(static e => e.Action == OperatorLogAction.OperationConfirmed);
    }

    [Fact]
    public async Task should_answer_400_on_the_cursor_without_logging_a_failed_chunk_when_the_runner_refuses_the_cursor()
    {
        _store.SeedFailed(3);
        await using var app = await _StartAsync();
        using var client = ShellTestHost.Client(app);
        var cookie = await ShellTestHost.SignInAsync(client, _Operator, AbortToken);
        var scope = await _ConfirmAsync(client, cookie);
#pragma warning disable MA0015 // False positive: the exception stands in for one a runner throws, naming the runner's own parameter.
        Module(app).ChunkFailure = new ArgumentException("'bogus' is not an Operation cursor.", "request");
#pragma warning restore MA0015

        using var response = await PostAsync(
            client,
            $"{Base}/{FakeCommandModule.Requeue}/chunks",
            new
            {
                token = scope.GetProperty("token").GetString(),
                confirmed = true,
                typedCount = scope.GetProperty("count").GetInt64(),
                cursor = "bogus",
            },
            cookie,
            AbortToken
        );

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var problem = await ReadAsync(response, AbortToken);
        // The developer-facing "(Parameter 'request')" suffix is dropped: the operator never named that parameter.
        problem
            .GetProperty("errors")
            .GetProperty("cursor")[0]
            .GetString()
            .Should()
            .Be("'bogus' is not an Operation cursor.");
        _log.Entries.Should().NotContain(static e => e.Action == OperatorLogAction.OperationChunk);
    }

    [Theory]
    [InlineData(
        """{"filter":{"status":"Failed","status":"Succeeded"},"reason":"incident 42"}""",
        "body",
        "json",
        "The request body must be a JSON object that names each field once."
    )]
    [InlineData(
        """{"filter":{"status":"Failed"},"filter":{"status":"Succeeded"},"reason":"incident 42"}""",
        "body",
        "json",
        "The request body must be a JSON object that names each field once."
    )]
    [InlineData("""{"filter":null,"reason":"incident 42"}""", "filter", "required", null)]
    public async Task should_refuse_a_confirm_with_repeated_or_null_filter_fields_without_calling_the_runner(
        string json,
        string field,
        string rule,
        string? expectedMessage
    )
    {
        _store.SeedFailed(3);
        await using var app = await _StartAsync();
        using var client = ShellTestHost.Client(app);
        var cookie = await ShellTestHost.SignInAsync(client, _Operator, AbortToken);
        Module(app).PrepareFailure = new InvalidOperationException("The runner must not be asked for a scope.");

        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        using var response = await PostAsync(
            client,
            $"{Base}/{FakeCommandModule.Requeue}/confirm",
            content,
            cookie,
            AbortToken
        );

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var problem = await ReadAsync(response, AbortToken);
        problem.GetProperty("rules").GetProperty(field).GetString().Should().Be(rule);

        if (expectedMessage is not null)
        {
            problem.GetProperty("errors").GetProperty(field)[0].GetString().Should().Be(expectedMessage);
        }

        _log.Entries.Should().BeEmpty();
    }

    [Theory]
    [InlineData("filter")]
    [InlineData("cursor")]
    [InlineData("mark")]
    [InlineData("highWaterMark")]
    [InlineData("commandId")]
    [InlineData("request")]
    public async Task should_answer_400_for_exact_argument_exception_naming_a_request_field(string paramName)
    {
        _store.SeedFailed(3);
        await using var app = await _StartAsync();
        using var client = ShellTestHost.Client(app);
        var cookie = await ShellTestHost.SignInAsync(client, _Operator, AbortToken);
        var scope = await _ConfirmAsync(client, cookie);
#pragma warning disable MA0015 // False positive: stands in for a runner refusal naming one of the contract's parameter names.
        Module(app).ChunkFailure = new ArgumentException("Refused by runner.", paramName);
#pragma warning restore MA0015

        using var response = await PostAsync(
            client,
            $"{Base}/{FakeCommandModule.Requeue}/chunks",
            new
            {
                token = scope.GetProperty("token").GetString(),
                confirmed = true,
                typedCount = scope.GetProperty("count").GetInt64(),
                cursor = "c1",
            },
            cookie,
            AbortToken
        );

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        _log.Entries.Should().NotContain(static e => e.Action == OperatorLogAction.OperationChunk);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("outOfRange")]
    [InlineData("unknownParam")]
    [InlineData("missingParam")]
    public async Task should_propagate_non_refusal_argument_exceptions_from_confirm_as_server_errors(string kind)
    {
        _store.SeedFailed(3);
        await using var app = await _StartAsync();
        using var client = ShellTestHost.Client(app);
        var cookie = await ShellTestHost.SignInAsync(client, _Operator, AbortToken);
        var failure = _NonRefusalException(kind);
        Module(app).PrepareFailure = failure;

        var act = async () =>
        {
            using var response = await PostAsync(
                client,
                $"{Base}/{FakeCommandModule.Requeue}/confirm",
                new { filter = new { queue = "default" }, reason = _Reason },
                cookie,
                AbortToken
            );

            return response.StatusCode;
        };

        var thrown = await act.Should().ThrowAsync<ArgumentException>();
        thrown.Which.Should().BeSameAs(failure);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("outOfRange")]
    [InlineData("unknownParam")]
    [InlineData("missingParam")]
    public async Task should_propagate_and_log_non_refusal_argument_exceptions_from_chunk_as_failed_chunk(string kind)
    {
        _store.SeedFailed(3);
        await using var app = await _StartAsync();
        using var client = ShellTestHost.Client(app);
        var cookie = await ShellTestHost.SignInAsync(client, _Operator, AbortToken);
        var scope = await _ConfirmAsync(client, cookie);
        var failure = _NonRefusalException(kind);
        Module(app).ChunkFailure = failure;

        var act = async () =>
        {
            using var response = await PostAsync(
                client,
                $"{Base}/{FakeCommandModule.Requeue}/chunks",
                new
                {
                    token = scope.GetProperty("token").GetString(),
                    confirmed = true,
                    typedCount = scope.GetProperty("count").GetInt64(),
                    cursor = "c1",
                },
                cookie,
                AbortToken
            );

            return response.StatusCode;
        };

        var thrown = await act.Should().ThrowAsync<ArgumentException>();
        thrown.Which.Should().BeSameAs(failure);
        _log.Entries.Should()
            .ContainSingle(static e => e.Action == OperatorLogAction.OperationChunk && e.Failed == 500);
    }

    [Fact]
    public async Task should_answer_400_when_the_chunk_cursor_exceeds_the_length_limit()
    {
        _store.SeedFailed(3);
        await using var app = await _StartAsync();
        using var client = ShellTestHost.Client(app);
        var cookie = await ShellTestHost.SignInAsync(client, _Operator, AbortToken);
        var scope = await _ConfirmAsync(client, cookie);
        var longCursor = new string('c', 1_025);

        using var response = await PostAsync(
            client,
            $"{Base}/{FakeCommandModule.Requeue}/chunks",
            new
            {
                token = scope.GetProperty("token").GetString(),
                confirmed = true,
                typedCount = scope.GetProperty("count").GetInt64(),
                cursor = longCursor,
            },
            cookie,
            AbortToken
        );

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var problem = await ReadAsync(response, AbortToken);
        problem.GetProperty("rules").GetProperty("cursor").GetString().Should().Be("maxLength");
        Module(app).Chunks.Should().BeEmpty();
        _log.Entries.Should().NotContain(static e => e.Action == OperatorLogAction.OperationChunk);
    }

    [Fact]
    public async Task should_accept_a_chunk_cursor_at_the_exact_length_limit()
    {
        _store.SeedFailed(3);
        await using var app = await _StartAsync();
        using var client = ShellTestHost.Client(app);
        var cookie = await ShellTestHost.SignInAsync(client, _Operator, AbortToken);
        var scope = await _ConfirmAsync(client, cookie);
        var exactLimitCursor = new string('a', 1_024);

        using var response = await PostAsync(
            client,
            $"{Base}/{FakeCommandModule.Requeue}/chunks",
            new
            {
                token = scope.GetProperty("token").GetString(),
                confirmed = true,
                typedCount = scope.GetProperty("count").GetInt64(),
                cursor = exactLimitCursor,
            },
            cookie,
            AbortToken
        );

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        Module(app).Chunks.Should().ContainSingle().Which.Cursor.Should().Be(exactLimitCursor);
        _log.Entries.Should()
            .ContainSingle(e =>
                e.Action == OperatorLogAction.OperationChunk
                && string.Equals(e.Cursor, exactLimitCursor, StringComparison.Ordinal)
                && e.Done == 3
            );
    }

    private static ArgumentException _NonRefusalException(string kind) =>
        kind switch
        {
#pragma warning disable MA0015 // False positive: stands in for internal store/dependency argument exceptions.
            "null" => new ArgumentNullException("filter", "Internal null reference."),
            "outOfRange" => new ArgumentOutOfRangeException("cursor", "Internal index out of range."),
            "unknownParam" => new ArgumentException("Duplicate key in internal map.", "storeKey"),
            _ => new ArgumentException("Internal argument error without parameter name."),
#pragma warning restore MA0015
        };

    private Task<WebApplication> _StartAsync()
    {
        return CommandTestHost.StartAsync(
            new CommandTestHostOptions
            {
                Store = _store,
                Time = _time,
                Log = _log,
            },
            AbortToken
        );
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
