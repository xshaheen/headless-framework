// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Hosting;
using Headless.Testing.Tests;
using Microsoft.Extensions.Time.Testing;

namespace Tests.Retention;

public sealed class RetentionDrainRunnerTests : TestBase
{
    [Fact]
    public async Task should_stop_when_a_batch_returns_fewer_rows_than_batch_size()
    {
        // given
        var options = new RetentionBatchOptions { BatchSize = 10, MaxBatchesPerRun = 5 };
        var counts = new Queue<int>([10, 10, 4]);

        // when
        var result = await RetentionDrainRunner.RunAsync(
            options,
            (batchSize, _) =>
            {
                batchSize.Should().Be(10);
                return ValueTask.FromResult(counts.Dequeue());
            },
            cancellationToken: AbortToken
        );

        // then
        result.DeletedCount.Should().Be(24);
        result.BatchesExecuted.Should().Be(3);
        result.HasMore.Should().BeFalse();
        result.FailedSideEffects.Should().Be(0);
    }

    [Fact]
    public async Task should_continue_past_partial_deletion_batches_when_step_reports_more_candidates()
    {
        // given: e.g. a batch where some rows had blob-delete failures so DeletedCount < BatchSize, yet cursor has more
        var options = new RetentionPolicyOptions { BatchSize = 5, MaxBatchesPerRun = 5 };
        var steps = new Queue<RetentionBatchStep>([
            new(DeletedCount: 2, HasMoreCandidates: true, FailedSideEffects: 3),
            new(DeletedCount: 0, HasMoreCandidates: true, FailedSideEffects: 5),
            new(DeletedCount: 3, HasMoreCandidates: false, FailedSideEffects: 0),
        ]);

        // when
        var result = await RetentionDrainRunner.RunAsync(
            options,
            (_, _) => ValueTask.FromResult(steps.Dequeue()),
            cancellationToken: AbortToken
        );

        // then
        result.DeletedCount.Should().Be(5);
        result.BatchesExecuted.Should().Be(3);
        result.HasMore.Should().BeFalse();
        result.FailedSideEffects.Should().Be(8);
    }

    [Fact]
    public async Task should_stop_at_max_batches_per_run_and_report_has_more()
    {
        // given
        var options = new RetentionBatchOptions { BatchSize = 10, MaxBatchesPerRun = 3 };
        var calls = 0;

        // when
        var result = await RetentionDrainRunner.RunAsync(
            options,
            (batchSize, _) =>
            {
                calls++;
                return ValueTask.FromResult(batchSize);
            },
            cancellationToken: AbortToken
        );

        // then
        calls.Should().Be(3);
        result.DeletedCount.Should().Be(30);
        result.BatchesExecuted.Should().Be(3);
        result.HasMore.Should().BeTrue();
    }

    [Fact]
    public async Task should_stop_when_monotonic_elapsed_duration_reaches_max_run_duration()
    {
        // given
        var clock = new FakeTimeProvider();
        var options = new RetentionBatchOptions
        {
            BatchSize = 10,
            MaxBatchesPerRun = 10,
            MaxRunDuration = TimeSpan.FromSeconds(5),
        };
        var calls = 0;

        // when
        var result = await RetentionDrainRunner.RunAsync(
            options,
            (batchSize, _) =>
            {
                calls++;
                clock.Advance(TimeSpan.FromSeconds(3));
                return ValueTask.FromResult(batchSize);
            },
            timeProvider: clock,
            cancellationToken: AbortToken
        );

        // then: 1st batch -> 3s (<5s), 2nd batch -> 6s (>=5s) -> stops with HasMore = true
        calls.Should().Be(2);
        result.DeletedCount.Should().Be(20);
        result.BatchesExecuted.Should().Be(2);
        result.HasMore.Should().BeTrue();
    }

    [Fact]
    public async Task should_fail_fast_on_first_batch_exception_without_retrying()
    {
        // given
        var options = new RetentionBatchOptions { BatchSize = 10, MaxBatchesPerRun = 5 };
        var calls = 0;

        // when
        var act = async () =>
            await RetentionDrainRunner.RunAsync(
                options,
                (_, _) =>
                {
                    calls++;
                    if (calls == 2)
                    {
                        throw new InvalidOperationException("Database unavailable.");
                    }

                    return ValueTask.FromResult(10);
                },
                cancellationToken: AbortToken
            );

        // then
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("Database unavailable.");
        calls.Should().Be(2);
    }

    [Fact]
    public async Task should_honor_cancellation_token_between_batches()
    {
        // given
        var options = new RetentionBatchOptions { BatchSize = 10, MaxBatchesPerRun = 5 };
        using var cts = new CancellationTokenSource();
        var calls = 0;

        // when
        var act = async () =>
            await RetentionDrainRunner.RunAsync(
                options,
                (_, _) =>
                {
                    calls++;
                    cts.Cancel();
                    return ValueTask.FromResult(10);
                },
                cancellationToken: cts.Token
            );

        // then
        await act.Should().ThrowAsync<OperationCanceledException>();
        calls.Should().Be(1);
    }

    [Theory]
    [InlineData(0, 20, 30)]
    [InlineData(4_001, 20, 30)]
    [InlineData(500, 0, 30)]
    [InlineData(500, 1_001, 30)]
    [InlineData(500, 20, 0)]
    [InlineData(500, 20, 601)]
    public void should_reject_out_of_range_batch_options(int batchSize, int maxBatches, int maxDurationSeconds)
    {
        // given
        var validator = new RetentionBatchOptionsValidator();
        var options = new RetentionBatchOptions
        {
            BatchSize = batchSize,
            MaxBatchesPerRun = maxBatches,
            MaxRunDuration = TimeSpan.FromSeconds(maxDurationSeconds),
        };

        // when
        var result = validator.Validate(options);

        // then
        result.IsValid.Should().BeFalse();
    }

    [Fact]
    public void should_accept_default_batch_and_policy_options()
    {
        new RetentionBatchOptionsValidator().Validate(new RetentionBatchOptions()).IsValid.Should().BeTrue();
        new RetentionPolicyOptionsValidator().Validate(new RetentionPolicyOptions()).IsValid.Should().BeTrue();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(36_501)]
    public void should_reject_non_positive_or_excessive_policy_window(int days)
    {
        // given
        var validator = new RetentionPolicyOptionsValidator();
        var options = new RetentionPolicyOptions { Window = TimeSpan.FromDays(days) };

        // when
        var result = validator.Validate(options);

        // then
        result.IsValid.Should().BeFalse();
    }
}
