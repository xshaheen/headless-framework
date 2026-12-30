// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless;
using Headless.Jobs;
using Headless.Sql;
using Headless.Sql.PostgreSql;
using Headless.Testing.Tests;
using Microsoft.Extensions.Logging.Abstractions;

namespace Tests.Sql;

/// <summary>
/// A tree delete starts over when a child appended after discovery fails the parent's foreign key. The fault is raised
/// while the connection opens, which the runner does not treat as transient, so every open counted is one delete attempt.
/// </summary>
public sealed class JobsTreeDeleteRetryTests : TestBase
{
    private const string _ForeignKeyViolation = "23503";
    private const string _UniqueViolation = "23505";

    [Fact]
    public async Task should_give_up_on_a_tree_that_keeps_gaining_children()
    {
        var opens = 0;
        var store = _Store(() =>
        {
            opens++;

            return new StoreFault(_ForeignKeyViolation);
        });

        var act = () => store.RemoveTimeJobsAsync([Guid.NewGuid()], AbortToken);

        await act.Should().ThrowExactlyAsync<StoreFault>();
        opens.Should().Be(4);
    }

    [Fact]
    public async Task should_stop_retrying_once_the_caller_cancels()
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        var opens = 0;
        var store = _Store(() =>
        {
            opens++;
            cancellation.Cancel();

            return new StoreFault(_ForeignKeyViolation);
        });

        var act = () => store.RemoveTimeJobsAsync([Guid.NewGuid()], cancellation.Token);

        await act.Should().ThrowAsync<Exception>();
        opens.Should().Be(1);
    }

    [Fact]
    public async Task should_not_retry_a_fault_that_a_new_discovery_cannot_resolve()
    {
        var opens = 0;
        var store = _Store(() =>
        {
            opens++;

            return new StoreFault(_UniqueViolation);
        });

        var act = () => store.RemoveTimeJobsAsync([Guid.NewGuid()], AbortToken);

        await act.Should().ThrowExactlyAsync<StoreFault>();
        opens.Should().Be(1);
    }

    [Fact]
    public async Task should_not_reach_the_store_for_no_identifiers()
    {
        var opens = 0;
        var store = _Store(() =>
        {
            opens++;

            return new StoreFault(_ForeignKeyViolation);
        });

        var removed = await store.RemoveTimeJobsAsync([], AbortToken);

        removed.Should().Be(0);
        opens.Should().Be(0);
    }

    private static RelationalJobPersistenceProvider _Store(Func<Exception> openFault)
    {
        var provider = new RelationalJobsProvider(
            PostgreSqlDialect.Instance,
            "UseTest",
            "Headless.Jobs.Test",
            "jobs-storage-test",
            static (_, _, _) => throw new NotSupportedException(),
            static _ => { },
            static (_, _) => throw new NotSupportedException()
        );
        var storage = RelationalJobsStorage.Create(
            provider,
            () =>
            {
                var connection = Substitute.For<DbConnection>();
                connection.OpenAsync(Arg.Any<CancellationToken>()).Returns(_ => Task.FromException(openFault()));

                return connection;
            },
            30,
            "jobs"
        );

        return new RelationalJobPersistenceProvider(
            storage,
            TimeProvider.System,
            Substitute.For<IGuidGenerator>(),
            ownerIdentity: null!,
            new SchedulerOptionsBuilder(),
            NullLogger<RelationalJobPersistenceProvider>.Instance
        );
    }

    private sealed class StoreFault(string sqlState) : DbException($"the store refused with {sqlState}")
    {
        public override string SqlState => sqlState;
    }
}
