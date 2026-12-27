// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using Headless.Coordination;
using Headless.Serializer;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace Tests;

[Collection<SqliteMembershipFixture>]
public sealed class SqliteMembershipPruneThrottleTests(SqliteMembershipFixture fixture) : TestBase
{
    [Fact]
    public async Task should_throttle_the_retention_prune_on_the_registered_clock()
    {
        var cluster = $"cluster-{Guid.NewGuid():N}";
        await using var node = await fixture.CreateLongLivedNodeAsync(cluster, "node-a", AbortToken);
        await node.Membership.RegisterAsync(AbortToken);

        var options = node.Services.GetRequiredService<IOptions<CoordinationOptions>>();
        var clock = new FakeTimeProvider();
        var store = new RelationalMembershipStore(
            node.Services.GetRequiredService<RelationalCoordinationStorage>(),
            options,
            node.Services.GetRequiredKeyedService<IJsonSerializer>(CoordinationOptions.JsonSerializerServiceKey),
            clock,
            NullLogger<RelationalMembershipStore>.Instance
        );

        // The first read prunes and starts the throttle window.
        (await store.ReadLivenessAsync(AbortToken)).Should().ContainSingle();

        // Age the node's rows past retention on the store's clock, so the next prune that runs removes them.
        var retention = options.Value.DeadThreshold + options.Value.DeadRetentionWindow;
        await fixture.ShiftAsync(cluster, "node-a", -(retention + TimeSpan.FromMinutes(1)), AbortToken);

        // A snapshot hides rows past retention whether or not they were pruned, so the stored rows are the evidence.
        clock.Advance(store.MinPruneInterval - TimeSpan.FromSeconds(1));
        await store.ReadLivenessAsync(AbortToken);
        (await fixture.ReadRowsAsync(cluster, AbortToken))
            .Liveness.Should()
            .ContainSingle("the throttle window has not elapsed on the registered clock");

        clock.Advance(TimeSpan.FromSeconds(1));
        await store.ReadLivenessAsync(AbortToken);
        (await fixture.ReadRowsAsync(cluster, AbortToken))
            .Liveness.Should()
            .BeEmpty("the registered clock passed the throttle window, so the read pruned the aged row");
    }

    [Fact]
    public async Task should_honor_caller_cancellation_during_the_retention_prune()
    {
        var cluster = $"cluster-{Guid.NewGuid():N}";
        await using var node = await fixture.CreateLongLivedNodeAsync(cluster, "node-a", AbortToken);

        var realStorage = node.Services.GetRequiredService<RelationalCoordinationStorage>();
        var openEntered = new TaskCompletionSource<CancellationToken>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var openCalls = 0;

        var storage = realStorage with
        {
            CreateConnection = () =>
                new BlockingOpenDbConnection(
                    token =>
                    {
                        Interlocked.Increment(ref openCalls);
                        openEntered.TrySetResult(token);
                    },
                    release.Task
                ),
        };

        var store = new RelationalMembershipStore(
            storage,
            node.Services.GetRequiredService<IOptions<CoordinationOptions>>(),
            node.Services.GetRequiredKeyedService<IJsonSerializer>(CoordinationOptions.JsonSerializerServiceKey),
            new FakeTimeProvider(),
            NullLogger<RelationalMembershipStore>.Instance
        );

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        var read = store.ReadLivenessAsync(cts.Token).AsTask();

        try
        {
            var pruneToken = await openEntered.Task.Bounded();
            await cts.CancelAsync();

            pruneToken
                .IsCancellationRequested.Should()
                .BeTrue("the prune before a liveness read must honor the caller's cancellation token");
            await FluentActions.Awaiting(() => read).Should().ThrowAsync<OperationCanceledException>();
            openCalls.Should().Be(1);
        }
        finally
        {
            release.TrySetCanceled(CancellationToken.None);
            try
            {
                await read;
            }
            catch (OperationCanceledException) { }
        }
    }

    private sealed class BlockingOpenDbConnection(Action<CancellationToken> onOpen, Task release) : DbConnection
    {
        [AllowNull]
        public override string ConnectionString { get; set; } = string.Empty;

        public override string Database => string.Empty;

        public override string DataSource => string.Empty;

        public override string ServerVersion => string.Empty;

        public override ConnectionState State => ConnectionState.Closed;

        public override void ChangeDatabase(string databaseName) => throw new NotSupportedException();

        public override void Close() { }

        public override void Open() => throw new NotSupportedException();

        public override async Task OpenAsync(CancellationToken cancellationToken)
        {
            onOpen(cancellationToken);
            await release.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) =>
            throw new NotSupportedException();

        protected override DbCommand CreateDbCommand() => throw new NotSupportedException();
    }
}
