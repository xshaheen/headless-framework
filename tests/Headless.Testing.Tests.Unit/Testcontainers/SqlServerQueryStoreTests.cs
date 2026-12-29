// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Reflection;
using Headless.Testing.Testcontainers;
using Headless.Testing.Tests;
using Microsoft.Data.SqlClient;

namespace Tests.Testcontainers;

public sealed class SqlServerQueryStoreTests : TestBase
{
    [Fact]
    public async Task should_normalize_mid_flight_sql_exception_in_disable_and_read_when_cancelled()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var sqlException = CreateSqlException(0, "Operation cancelled by user.");

        var disableThrown = await FluentActions
            .Awaiting(() => SqlServerQueryStore.DisableCoreAsync(_ => Task.FromException(sqlException), cts.Token))
            .Should()
            .ThrowAsync<OperationCanceledException>();

        disableThrown.Which.CancellationToken.Should().Be(cts.Token);
        disableThrown.Which.InnerException.Should().BeSameAs(sqlException);

        var readThrown = await FluentActions
            .Awaiting(() =>
                SqlServerQueryStore.ReadCoreAsync(
                    _ => Task.FromException<IReadOnlyList<SqlServerQueryStorePlan>>(sqlException),
                    cts.Token
                )
            )
            .Should()
            .ThrowAsync<OperationCanceledException>();

        readThrown.Which.CancellationToken.Should().Be(cts.Token);
        readThrown.Which.InnerException.Should().BeSameAs(sqlException);
    }

    [Fact]
    public async Task should_normalize_mid_flight_invalid_operation_exception_in_disable_and_read_when_cancelled()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var invalidOperation = new InvalidOperationException("Operation cancelled by user.");

        var disableThrown = await FluentActions
            .Awaiting(() => SqlServerQueryStore.DisableCoreAsync(_ => Task.FromException(invalidOperation), cts.Token))
            .Should()
            .ThrowAsync<OperationCanceledException>();

        disableThrown.Which.CancellationToken.Should().Be(cts.Token);
        disableThrown.Which.InnerException.Should().BeSameAs(invalidOperation);

        var readThrown = await FluentActions
            .Awaiting(() =>
                SqlServerQueryStore.ReadCoreAsync(
                    _ => Task.FromException<IReadOnlyList<SqlServerQueryStorePlan>>(invalidOperation),
                    cts.Token
                )
            )
            .Should()
            .ThrowAsync<OperationCanceledException>();

        readThrown.Which.CancellationToken.Should().Be(cts.Token);
        readThrown.Which.InnerException.Should().BeSameAs(invalidOperation);
    }

    [Fact]
    public async Task should_preserve_invalid_operation_and_sql_exceptions_when_token_is_not_cancelled()
    {
        await using var closedConnection = new SqlConnection();

        await FluentActions
            .Awaiting(() => SqlServerQueryStore.DisableAsync(closedConnection, AbortToken))
            .Should()
            .ThrowAsync<InvalidOperationException>();

        await FluentActions
            .Awaiting(() => SqlServerQueryStore.ReadAsync(closedConnection, cancellationToken: AbortToken))
            .Should()
            .ThrowAsync<InvalidOperationException>();

        var invalidOperation = new InvalidOperationException("Connection is closed.");
        var sqlException = CreateSqlException(50000, "Database error.");

        (
            await FluentActions
                .Awaiting(() =>
                    SqlServerQueryStore.DisableCoreAsync(_ => Task.FromException(invalidOperation), AbortToken)
                )
                .Should()
                .ThrowAsync<InvalidOperationException>()
        )
            .Which.Should()
            .BeSameAs(invalidOperation);

        (
            await FluentActions
                .Awaiting(() =>
                    SqlServerQueryStore.ReadCoreAsync(
                        _ => Task.FromException<IReadOnlyList<SqlServerQueryStorePlan>>(invalidOperation),
                        AbortToken
                    )
                )
                .Should()
                .ThrowAsync<InvalidOperationException>()
        )
            .Which.Should()
            .BeSameAs(invalidOperation);

        (
            await FluentActions
                .Awaiting(() => SqlServerQueryStore.DisableCoreAsync(_ => Task.FromException(sqlException), AbortToken))
                .Should()
                .ThrowAsync<SqlException>()
        )
            .Which.Should()
            .BeSameAs(sqlException);

        (
            await FluentActions
                .Awaiting(() =>
                    SqlServerQueryStore.ReadCoreAsync(
                        _ => Task.FromException<IReadOnlyList<SqlServerQueryStorePlan>>(sqlException),
                        AbortToken
                    )
                )
                .Should()
                .ThrowAsync<SqlException>()
        )
            .Which.Should()
            .BeSameAs(sqlException);
    }

    [Fact]
    public async Task should_leave_operation_canceled_and_unrelated_exceptions_unchanged_when_cancelled()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var canceled = new OperationCanceledException("Already cancelled.", cts.Token);
        var unrelated = new FormatException("Unexpected error.");

        (
            await FluentActions
                .Awaiting(() => SqlServerQueryStore.DisableCoreAsync(_ => Task.FromException(canceled), cts.Token))
                .Should()
                .ThrowAsync<OperationCanceledException>()
        )
            .Which.Should()
            .BeSameAs(canceled);

        (
            await FluentActions
                .Awaiting(() =>
                    SqlServerQueryStore.ReadCoreAsync(
                        _ => Task.FromException<IReadOnlyList<SqlServerQueryStorePlan>>(canceled),
                        cts.Token
                    )
                )
                .Should()
                .ThrowAsync<OperationCanceledException>()
        )
            .Which.Should()
            .BeSameAs(canceled);

        (
            await FluentActions
                .Awaiting(() => SqlServerQueryStore.DisableCoreAsync(_ => Task.FromException(unrelated), cts.Token))
                .Should()
                .ThrowAsync<FormatException>()
        )
            .Which.Should()
            .BeSameAs(unrelated);

        (
            await FluentActions
                .Awaiting(() =>
                    SqlServerQueryStore.ReadCoreAsync(
                        _ => Task.FromException<IReadOnlyList<SqlServerQueryStorePlan>>(unrelated),
                        cts.Token
                    )
                )
                .Should()
                .ThrowAsync<FormatException>()
        )
            .Which.Should()
            .BeSameAs(unrelated);
    }

    [Fact]
    public async Task should_normalize_linked_token_cancellation_to_callers_token_in_enable_core()
    {
        using var callerCts = new CancellationTokenSource();
        var disableCalled = false;

        var act = () =>
            SqlServerQueryStore.EnableCoreAsync(
                async ct =>
                {
                    using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    await callerCts.CancelAsync();
                    linked.Token.ThrowIfCancellationRequested();
                },
                _ =>
                {
                    disableCalled = true;
                    return Task.CompletedTask;
                },
                callerCts.Token
            );

        var thrown = await act.Should().ThrowAsync<OperationCanceledException>();
        thrown.Which.CancellationToken.Should().Be(callerCts.Token);
        disableCalled.Should().BeTrue();
    }

    internal static SqlException CreateSqlException(int number, string message)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;

        var errorConstructor = typeof(SqlError)
            .GetConstructors(flags)
            .FirstOrDefault(candidate =>
            {
                var parameters = candidate.GetParameters();

                return parameters.Length == 9
                    && parameters[7].ParameterType == typeof(int)
                    && parameters[8].ParameterType == typeof(Exception);
            })
            ?? throw new InvalidOperationException("Microsoft.Data.SqlClient no longer exposes the SqlError shape.");

        var errors = (SqlErrorCollection?)
            Activator.CreateInstance(typeof(SqlErrorCollection), flags, binder: null, args: null, culture: null)
            ?? throw new InvalidOperationException("Microsoft.Data.SqlClient no longer exposes SqlErrorCollection.");

        var add = typeof(SqlErrorCollection).GetMethod("Add", flags)
            ?? throw new InvalidOperationException(
                "Microsoft.Data.SqlClient no longer exposes SqlErrorCollection.Add."
            );

        var error = errorConstructor.Invoke([
            number,
            (byte)1,
            (byte)11,
            "headless-tests",
            message,
            string.Empty,
            1,
            0,
            null,
        ]);
        add.Invoke(errors, [error]);

        var create = typeof(SqlException).GetMethod(
            "CreateException",
            BindingFlags.Static | BindingFlags.NonPublic,
            binder: null,
            [typeof(SqlErrorCollection), typeof(string)],
            modifiers: null
        ) ?? throw new InvalidOperationException("Microsoft.Data.SqlClient no longer exposes SqlException factory.");

        return (SqlException)create.Invoke(null, [errors, "17.00.0000"])!;
    }
}
