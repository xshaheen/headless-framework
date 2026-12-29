// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Testing.Tests;
using Headless.UnitOfWork.Internal;

namespace Tests;

/// <summary>The flow signal that a message is handled inside a raw-connection inbox, and where it ends.</summary>
public sealed class RawInboxAttemptTests : TestBase
{
    [Fact]
    public async Task should_refuse_across_awaits_and_stop_when_the_attempt_ends()
    {
        // given
        var refused = false;

        // when
        using (RawInboxAttempt.Enter())
        {
            await Task.Yield();
            refused = RawInboxAttempt.IsRunning;
        }

        // then
        refused.Should().BeTrue();
        FluentActions.Invoking(RawInboxAttempt.ThrowIfRunning).Should().NotThrow();
    }

    [Fact]
    public void should_name_the_storage_that_joins_and_the_way_to_opt_out()
    {
        // given
        using var attempt = RawInboxAttempt.Enter();

        // when
        var act = RawInboxAttempt.ThrowIfRunning;

        // then
        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage("*UsePostgreSqlEntityFramework<TContext>()*UseSqlServerEntityFramework<TContext>()*")
            .WithMessage("*EnableTransactionalInbox = false*MinimumInboxGuarantee = InboxGuarantee.Durable*");
    }

    [Fact]
    public async Task should_not_follow_a_task_that_outlives_the_attempt()
    {
        // given: a task the consumer starts and does not await
        var attemptEnded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<(bool During, bool After)> background;

        using (RawInboxAttempt.Enter())
        {
            background = readAroundTheEndAsync();
        }

        // when
        attemptEnded.SetResult();

        // then
        (await background.Bounded()).Should().Be((true, false));

        async Task<(bool, bool)> readAroundTheEndAsync()
        {
            var during = RawInboxAttempt.IsRunning;
            await attemptEnded.Task;

            return (during, RawInboxAttempt.IsRunning);
        }
    }

    [Fact]
    public void should_exempt_only_the_store_save()
    {
        // given
        using var attempt = RawInboxAttempt.Enter();
        bool duringSave;

        // when
        using (RawInboxAttempt.ExemptStoreSave())
        {
            duringSave = RawInboxAttempt.IsRunning;
        }

        // then
        duringSave.Should().BeFalse();
        RawInboxAttempt.IsRunning.Should().BeTrue();
    }

    [Fact]
    public void should_allocate_nothing_outside_an_attempt()
    {
        // given: a warm-up pass, so the measured one counts no type loading
        checkEveryWay();
        var before = GC.GetAllocatedBytesForCurrentThread();

        // when
        for (var i = 0; i < 1_000; i++)
        {
            checkEveryWay();
        }

        // then
        (GC.GetAllocatedBytesForCurrentThread() - before).Should().Be(0);

        static void checkEveryWay()
        {
            RawInboxAttempt.ThrowIfRunning();
            using var exemption = RawInboxAttempt.ExemptStoreSave();
        }
    }
}
