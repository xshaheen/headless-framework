// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless;
using Headless.Jobs;
using Headless.Jobs.Testing;
using Headless.Primitives;
using Headless.Reliability;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>How a run ends when its job, or a middleware around it, returns an error instead of throwing.</summary>
public sealed class JobReturnedErrorTests : TestBase
{
    private const string _Function = "orders.reserve";

    private static readonly JobOptions _ThreeRetries = new()
    {
        Retries = 3,
        RetryDelays = [TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero],
    };

    private static readonly JobStepKey<ReservationResult> _ReserveKey = new(_Function, "v1");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_end_the_run_failed_without_a_retry_when_the_job_returns_a_business_error(bool withTimeout)
    {
        // given
        var error = Error.Conflict("orders:closed", "The order is closed.");
        var exhausted = new List<Exception?>();
        var handler = new RecordingExceptionHandler();
        await using var harness = JobWorkflowTestHarness
            .Create()
            .ConfigureServices(services => services.AddSingleton<IJobExceptionHandler>(handler))
            .ConfigureJobs(jobs =>
            {
                jobs.ConfigureRetries(retry =>
                    retry.OnExhausted = (context, _) =>
                    {
                        exhausted.Add(context.Exception);
                        return Task.CompletedTask;
                    }
                );

                if (withTimeout)
                {
                    jobs.DefaultTimeout(TimeSpan.FromMinutes(5));
                }
            })
            .AddJob<ReserveArgs>(_Function, (_, _) => ValueTask.FromResult<Result>(error))
            .Build();

        // when
        var id = await harness.Scheduler.EnqueueAsync(new ReserveArgs("1"), _ThreeRetries, AbortToken);
        await harness.RunUntilIdleAsync(cancellationToken: AbortToken);

        // then
        var job = (await harness.GetTimeJobAsync(id, AbortToken))!;
        job.Status.Should().Be(JobStatus.Failed);
        job.ExceptionMessage.Should().Contain("orders:closed: The order is closed.");
        job.FailureFingerprint.Should().Be(FailureFingerprint.Compute(error.ToException()));
        harness.InvocationCountForFunction(_Function).Should().Be(1);
        harness.Invocations.Should().ContainSingle().Which.Error.Should().Be(error);
        handler.Failures.Should().ContainSingle().Which.Should().BeOfType<ConflictException>();
        exhausted.Should().ContainSingle().Which.Should().BeOfType<ConflictException>();
    }

    [Fact]
    public async Task should_group_returned_errors_by_their_code()
    {
        // given
        await using var harness = JobWorkflowTestHarness
            .Create()
            .AddJob<ReserveArgs>(_Function, (context, _) =>
                ValueTask.FromResult<Result>(
                    context.Request.OrderId is "closed-1" or "closed-2"
                        ? Error.Conflict("orders:closed", $"Order {context.Request.OrderId} is closed.")
                        : Error.Conflict("orders:sold_out", "The stock is sold out.")
                )
            )
            .Build();

        // when
        var fingerprints = new List<string?>();
        foreach (var order in (string[])["closed-1", "closed-2", "sold-out"])
        {
            var id = await harness.Scheduler.EnqueueAsync(new ReserveArgs(order), AbortToken);
            await harness.RunUntilIdleAsync(cancellationToken: AbortToken);
            fingerprints.Add((await harness.GetTimeJobAsync(id, AbortToken))!.FailureFingerprint);
        }

        // then
        fingerprints[0].Should().NotBeNull().And.Be(fingerprints[1]);
        fingerprints[2].Should().NotBe(fingerprints[0]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_retry_by_the_failure_policy_when_the_returned_error_passes_with_time(bool isRateLimited)
    {
        // given
        Error error = isRateLimited ? Error.RateLimited(TimeSpan.FromSeconds(5)) : Error.Unavailable();
        var attempts = 0;
        await using var harness = JobWorkflowTestHarness
            .Create()
            .AddJob<ReserveArgs>(_Function, (_, _) =>
                ValueTask.FromResult(++attempts < 3 ? (Result)error : Result.Success)
            )
            .Build();

        // when
        var id = await harness.Scheduler.EnqueueAsync(new ReserveArgs("1"), _ThreeRetries, AbortToken);
        await harness.RunUntilIdleAsync(cancellationToken: AbortToken);

        // then
        var job = (await harness.GetTimeJobAsync(id, AbortToken))!;
        job.Status.Should().Be(JobStatus.Succeeded);
        job.RetryCount.Should().Be(2);
        attempts.Should().Be(3);
    }

    [Fact]
    public async Task should_apply_a_fail_rule_to_a_returned_transient_error()
    {
        // given
        var attempts = 0;
        await using var harness = JobWorkflowTestHarness
            .Create()
            .AddJob<ReserveArgs>(
                _Function,
                (_, _) =>
                {
                    attempts++;
                    return ValueTask.FromResult<Result>(Error.Unavailable());
                },
                failurePolicy: static () => new FailOnUnavailablePolicy()
            )
            .Build();

        // when
        var id = await harness.Scheduler.EnqueueAsync(new ReserveArgs("1"), AbortToken);
        await harness.RunUntilIdleAsync(cancellationToken: AbortToken);

        // then
        (await harness.GetTimeJobAsync(id, AbortToken))!.Status.Should().Be(JobStatus.Failed);
        attempts.Should().Be(1);
    }

    [Fact]
    public async Task should_not_retry_a_returned_error_when_a_scoped_service_then_throws_on_dispose()
    {
        // given
        await using var harness = JobWorkflowTestHarness
            .Create()
            .ConfigureServices(services => services.AddScoped<ThrowingScope>())
            .AddJob<ScopedRefusalJob, ReserveArgs>(_Function)
            .Build();

        // when
        var id = await harness.Scheduler.EnqueueAsync(new ReserveArgs("1"), _ThreeRetries, AbortToken);
        await harness.RunUntilIdleAsync(cancellationToken: AbortToken);

        // then
        var job = (await harness.GetTimeJobAsync(id, AbortToken))!;
        job.Status.Should().Be(JobStatus.Failed);
        job.ExceptionMessage.Should().Contain("orders:closed");
        harness.InvocationCountForFunction(_Function).Should().Be(1);
    }

    [Fact]
    public async Task should_discard_the_step_result_and_run_the_catch_step_when_a_step_returns_an_error()
    {
        // given
        await using var harness = JobWorkflowTestHarness
            .Create()
            .AddJob<ReserveArgs>(_Function, (context, _) =>
            {
                context.SetResult(_ReserveKey, new ReservationResult("hold-1"));
                return ValueTask.FromResult<Result>(Error.Conflict("orders:closed", "The order is closed."));
            })
            .AddJob<CaptureArgs>("orders.capture", (_, _) => ValueTask.FromResult(Result.Success))
            .AddJob<RefundArgs>("orders.refund", (_, _) => ValueTask.FromResult(Result.Success))
            .Build();
        var found = true;
        harness.Stub("refund", async (context, ct) =>
        {
            found = (await context.GetStepResultAsync(_ReserveKey, ct)).TryGetValue(out _);

            return Result.Success;
        });
        var builder = JobWorkflow.Named("order-flow").Start(new ReserveArgs("1"), _ThreeRetries);
        var root = builder.Root.Named(_ReserveKey);
        root.Then(new CaptureArgs("1")).Named("capture");
        root.Catch(new RefundArgs("1")).Named("refund");

        // when
        await harness.Scheduler.EnqueueAsync(builder.Build(), AbortToken);
        await harness.RunUntilIdleAsync(cancellationToken: AbortToken);

        // then
        harness.InvocationCountForFunction(_Function).Should().Be(1);
        harness.InvocationCount("capture").Should().Be(0);
        harness.InvocationCount("refund").Should().Be(1);
        found.Should().BeFalse();
    }

    [Fact]
    public async Task should_let_a_middleware_see_the_returned_error_and_decide_the_run()
    {
        // given
        var middleware = new ReplacingMiddleware { Replacement = Result.Success };
        await using var harness = JobWorkflowTestHarness
            .Create()
            .ConfigureServices(services => services.AddSingleton(middleware))
            .ConfigureJobs(jobs => jobs.Tune(_Function, job => job.UseExecuteMiddleware<ReplacingMiddleware>()))
            .AddJob<ReserveArgs>(_Function, (context, _) =>
                ValueTask.FromResult<Result>(
                    context.Request.OrderId is "closed"
                        ? Error.Conflict("orders:closed", "The order is closed.")
                        : Result.Success
                )
            )
            .Build();

        // when: the middleware turns the error into a success, then a success into an error
        var accepted = await harness.Scheduler.EnqueueAsync(new ReserveArgs("closed"), _ThreeRetries, AbortToken);
        await harness.RunUntilIdleAsync(cancellationToken: AbortToken);
        var seen = middleware.Seen;

        middleware.Replacement = Error.Forbidden("orders:held", "The order is held.");
        var refused = await harness.Scheduler.EnqueueAsync(new ReserveArgs("open"), _ThreeRetries, AbortToken);
        await harness.RunUntilIdleAsync(cancellationToken: AbortToken);

        // then
        seen!.Code.Should().Be("orders:closed");
        (await harness.GetTimeJobAsync(accepted, AbortToken))!.Status.Should().Be(JobStatus.Succeeded);
        var job = (await harness.GetTimeJobAsync(refused, AbortToken))!;
        job.Status.Should().Be(JobStatus.Failed);
        job.ExceptionMessage.Should().Contain("orders:held");
        harness.InvocationCount(refused).Should().Be(1);
    }

    [Fact]
    public async Task should_end_the_run_cancelled_when_it_asked_for_cancellation_and_then_returns_an_error()
    {
        // given
        await using var harness = JobWorkflowTestHarness
            .Create()
            .AddJob<ReserveArgs>(_Function, async (context, ct) =>
            {
                (await context.RequestCancellationAsync(ct)).Should().BeTrue();

                return Error.Conflict("orders:closed", "The order is closed.");
            })
            .Build();

        // when
        var id = await harness.Scheduler.EnqueueAsync(new ReserveArgs("1"), _ThreeRetries, AbortToken);
        await harness.RunUntilIdleAsync(cancellationToken: AbortToken);

        // then
        (await harness.GetTimeJobAsync(id, AbortToken))!.Status.Should().Be(JobStatus.Cancelled);
        harness.InvocationCount(id).Should().Be(1);
    }

    private sealed record ReserveArgs(string OrderId);

    private sealed record CaptureArgs(string OrderId);

    private sealed record RefundArgs(string OrderId);

    private sealed record ReservationResult(string HoldId);

    private sealed class FailOnUnavailablePolicy : FailurePolicy
    {
        protected override void Configure(FailurePolicyBuilder policy) =>
            policy.Immediate(3).FailOn<UnavailableException>();
    }

    private sealed class RecordingExceptionHandler : IJobExceptionHandler
    {
        public List<Exception> Failures { get; } = [];

        public Task HandleExceptionAsync(
            Exception exception,
            Guid jobId,
            JobType jobType,
            CancellationToken cancellationToken = default
        )
        {
            Failures.Add(exception);
            return Task.CompletedTask;
        }

        public Task HandleCanceledExceptionAsync(
            Exception exception,
            Guid jobId,
            JobType jobType,
            CancellationToken cancellationToken = default
        ) => Task.CompletedTask;
    }

    private sealed class ReplacingMiddleware : IJobExecuteMiddleware
    {
        public required Result Replacement { get; set; }

        public Error? Seen { get; private set; }

        public async Task<Result> InvokeAsync(
            JobExecuteContext context,
            JobExecuteNext next,
            CancellationToken cancellationToken = default
        )
        {
            var result = await next(cancellationToken);
            Seen = result.TryGetError(out var error) ? error : null;

            return Replacement;
        }
    }

    private sealed class ScopedRefusalJob(ThrowingScope scope) : IJob<ReserveArgs>
    {
        public ValueTask<Result> ExecuteAsync(JobContext<ReserveArgs> context, CancellationToken cancellationToken)
        {
            _ = scope;
            return ValueTask.FromResult<Result>(Error.Conflict("orders:closed", "The order is closed."));
        }
    }

    private sealed class ThrowingScope : IDisposable
    {
        public void Dispose() => throw new InvalidOperationException("scope disposal failed");
    }
}
