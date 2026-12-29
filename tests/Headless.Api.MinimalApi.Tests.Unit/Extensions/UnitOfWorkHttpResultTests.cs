// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Api;
using Headless.Primitives;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace Tests.Extensions;

/// <summary>
/// A block that answers with a Headless HTTP result rolls back on its failure, as one that returns the
/// <see cref="Result"/> does. <c>Results&lt;...&gt;</c> hides the failure, and is a build error (HF3003).
/// </summary>
public sealed class UnitOfWorkHttpResultTests : TestBase
{
    private static readonly Error _Refused = new ConflictError("test:refused", "The block refused.");

    [Fact]
    public async Task should_roll_back_when_the_block_returns_an_error_response()
    {
        (await _CountAfterAsync(() => _Refused.ToHttpResult())).Should().Be(0);
    }

    [Fact]
    public async Task should_roll_back_when_the_block_returns_a_failed_result_as_a_response()
    {
        (await _CountAfterAsync(() => Result.Failure(_Refused).ToHttpResult())).Should().Be(0);
        (await _CountAfterAsync(() => Result<int>.Failure(_Refused).ToHttpResult())).Should().Be(0);
        (await _CountAfterAsync(() => Result<int>.Failure(_Refused).ToAcceptedHttpResult())).Should().Be(0);
        (await _CountAfterAsync(() => Result.Failure(_Refused).ToAcceptedHttpResult())).Should().Be(0);
        (await _CountAfterAsync(() => Result<int>.Failure(_Refused).ToCreatedHttpResult(static id => $"/{id}")))
            .Should()
            .Be(0);
    }

    [Fact]
    public async Task should_roll_back_when_the_error_response_is_declared_as_the_interface()
    {
        (await _CountAfterAsync<IResult>(() => _Refused.ToHttpResult())).Should().Be(0);
    }

    [Fact]
    public async Task should_commit_when_the_block_returns_a_success_response()
    {
        (await _CountAfterAsync(() => Result.Success.ToHttpResult())).Should().Be(1);
        (await _CountAfterAsync(() => ((Result<int>)5).ToHttpResult())).Should().Be(1);
        (await _CountAfterAsync<IResult>(() => TypedResults.NoContent())).Should().Be(1);
    }

    /// <summary>Runs a block that inserts one row and answers, then counts the rows that stayed.</summary>
    private static async Task<long> _CountAfterAsync<TResponse>(Func<TResponse> answer)
    {
        await using var provider = new ServiceCollection().AddLogging().AddUnitOfWork().BuildServiceProvider();
        var factory = provider.GetRequiredService<IUnitOfWorkFactory>();
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(AbortToken);
        await _ExecuteAsync(connection, "CREATE TABLE probe (id INTEGER PRIMARY KEY)", AbortToken);

        _ = await factory.RunAsync(
            connection,
            async (_, ct) =>
            {
                await _ExecuteAsync(connection, "INSERT INTO probe DEFAULT VALUES", ct);

                return answer();
            },
            AbortToken
        );

        await using var count = connection.CreateCommand();
        count.CommandText = "SELECT COUNT(*) FROM probe";

        return (long)(await count.ExecuteScalarAsync(AbortToken))!;
    }

    private static async Task _ExecuteAsync(SqliteConnection connection, string sql, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(ct);
    }
}
