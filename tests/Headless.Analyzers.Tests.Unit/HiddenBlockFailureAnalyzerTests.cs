// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Immutable;
using Headless.Testing.Tests;
using Microsoft.CodeAnalysis;

namespace Tests;

public sealed class HiddenBlockFailureAnalyzerTests : TestBase
{
    private const string _Usings = """
        using Headless.Api;
        using Headless.UnitOfWork;
        using Microsoft.AspNetCore.Http;
        using Microsoft.AspNetCore.Http.HttpResults;
        using Microsoft.AspNetCore.Mvc;
        using Microsoft.Data.Sqlite;

        """;

    [Theory]
    [InlineData("Results<NoContent, ApiErrorHttpResult>")]
    [InlineData("Results<Ok<int>, NotFound, Conflict>")]
    [InlineData("IActionResult")]
    [InlineData("ActionResult")]
    [InlineData("ActionResult<int>")]
    [InlineData("ApiActionResult")]
    [InlineData("ApiActionResult<int>")]
    [InlineData("NotFoundResult")]
    public async Task should_refuse_a_block_whose_return_type_hides_the_failure(string returned)
    {
        var diagnostics = await _AnalyzeAsync(
            $"Task M(Func<IUnitOfWork, CancellationToken, Task<{returned}>> block) => factory.RunAsync(connection, block);"
        );

        var diagnostic = diagnostics.Should().ContainSingle().Subject;
        diagnostic.Id.Should().Be("HF3003");
        diagnostic
            .GetMessage(CultureInfo.InvariantCulture)
            .Should()
            .StartWith($"The block given to 'RunAsync' returns '{returned}'");
    }

    [Theory]
    // The type argument is inferred from the lambda.
    [InlineData(
        "Task M(bool ok) => factory.RunAsync(connection, async (unit, ct) => { await Task.Yield(); return Answer(ok); });"
    )]
    [InlineData("Task M() => factory.RunAsync(connection, BlockAsync);")]
    // The replaying overload gives the block its connection too.
    [InlineData(
        "Task M(bool ok) => factory.RunAsync(ct => new ValueTask<SqliteConnection>(connection), (unit, open, ct) => Task.FromResult(Answer(ok)));"
    )]
    // The static block that takes a state.
    [InlineData(
        "Task M(bool ok) => factory.RunAsync(connection, ok, static (unit, ok, ct) => Task.FromResult(Answer(ok)));"
    )]
    [InlineData(
        "Task M(bool ok) => factory.RunAsync(connection, ok, static async (unit, ok, ct) => { await Task.Yield(); return Answer(ok); }, CancellationToken.None);"
    )]
    // An application's own wrapper takes the same block.
    [InlineData("Task M(bool ok) => InUnitAsync(unit => Task.FromResult(Answer(ok)));")]
    [InlineData("Task M(bool ok) => InUnitAsync(unit => new ValueTask<Results<Ok, ApiErrorHttpResult>>(Answer(ok)));")]
    public async Task should_refuse_the_union_however_the_block_is_written(string member)
    {
        var diagnostics = await _AnalyzeAsync(member);

        diagnostics.Should().ContainSingle().Which.Id.Should().Be("HF3003");
    }

    [Theory]
    [InlineData("Result")]
    [InlineData("Result<int>")]
    [InlineData("ApiErrorHttpResult")]
    [InlineData("ApiHttpResult")]
    [InlineData("ApiHttpResult<int>")]
    [InlineData("int")]
    // Its value can be a Headless result, which the unit reads.
    [InlineData("IResult")]
    public async Task should_accept_a_block_whose_failure_the_unit_can_read(string returned)
    {
        var diagnostics = await _AnalyzeAsync(
            $"Task<{returned}> M(Func<IUnitOfWork, CancellationToken, Task<{returned}>> block) => factory.RunAsync(connection, block);"
        );

        diagnostics.Should().BeEmpty();
    }

    [Theory]
    [InlineData("Task M(Func<IUnitOfWork, CancellationToken, Task> block) => factory.RunAsync(connection, block);")]
    [InlineData(
        "Task<Result> M(bool ok) => factory.RunAsync(connection, ok, static (unit, ok, ct) => Task.FromResult(Result.Success));"
    )]
    // The state may hold the response type: only what the block returns counts.
    [InlineData(
        "Task M(bool ok) => factory.RunAsync(connection, Answer(ok), static (unit, answer, ct) => Task.CompletedTask);"
    )]
    // No unit of work, so nothing commits.
    [InlineData("static Task M(bool ok) => Task.Run(() => Task.FromResult(Answer(ok)));")]
    // The response is built after the block.
    [InlineData(
        """
        async Task<Results<NoContent, ApiErrorHttpResult>> M(Func<IUnitOfWork, CancellationToken, Task<Result>> block)
        {
            var result = await factory.RunAsync(connection, block);
            return result.TryGetError(out var error) ? error.ToHttpResult() : TypedResults.NoContent();
        }
        """
    )]
    public async Task should_stay_silent_when_no_block_returns_the_response(string member)
    {
        (await _AnalyzeAsync(member)).Should().BeEmpty();
    }

    private static Task<ImmutableArray<Diagnostic>> _AnalyzeAsync(string member)
    {
        return AnalyzerHarness.AnalyzeAsync(
            _Usings
                + $$"""
                public sealed class Handler(IUnitOfWorkFactory factory, SqliteConnection connection)
                {
                    static Results<Ok, ApiErrorHttpResult> Answer(bool ok) =>
                        ok ? TypedResults.Ok() : Error.Conflict("app:refused", "Refused").ToHttpResult();

                    static Task<Results<Ok, ApiErrorHttpResult>> BlockAsync(IUnitOfWork unit, CancellationToken ct) =>
                        Task.FromResult(Answer(ok: false));

                    static Task InUnitAsync<T>(Func<IUnitOfWork, Task<T>> block) => Task.CompletedTask;
                    static Task InUnitAsync<T>(Func<IUnitOfWork, ValueTask<T>> block) => Task.CompletedTask;

                    public {{member}}
                }
                """,
            AbortToken
        );
    }
}
