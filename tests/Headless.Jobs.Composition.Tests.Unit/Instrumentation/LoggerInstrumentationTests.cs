// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Diagnostics;
using Headless.Jobs;
using Headless.Jobs.Instrumentation;
using Headless.MultiTenancy;
using Headless.Testing.Tests;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Tests.Instrumentation;

/// <summary>
/// Pins <c>LoggerInstrumentation</c> as the single default <c>IJobsInstrumentation</c>: it must emit
/// <see cref="Activity"/> spans only when a listener is attached to <see cref="JobsDiagnostics.SourceName"/>
/// (no separate swap-implementation step exists anymore, per #695), and it must keep logging unconditionally
/// regardless of listener presence.
/// </summary>
[Collection<JobsInstrumentationCollection>]
public sealed class LoggerInstrumentationTests : TestBase
{
    [Fact]
    public void start_job_activity_returns_null_when_no_listener_is_attached()
    {
        // given
        var instrumentation = new LoggerInstrumentation(
            Substitute.For<ILogger<LoggerInstrumentation>>(),
            new StubOwnerIdentity()
        );
        var context = new JobExecutionState { JobId = Guid.NewGuid(), FunctionName = "SendEmail" };

        // when
        var activity = instrumentation.StartJobActivity("job.execute", context);

        // then
        activity.Should().BeNull();
    }

    [Fact]
    public void start_job_activity_produces_activity_with_expected_tags_when_listener_is_attached()
    {
        // given — builder-side subscription alone (an ActivityListener on JobsDiagnostics.SourceName) must
        // be enough; there is no second opt-in step to invoke.
        var instrumentation = new LoggerInstrumentation(
            Substitute.For<ILogger<LoggerInstrumentation>>(),
            new StubOwnerIdentity()
        );
        using var listener = _StartListener();

        var context = new JobExecutionState
        {
            JobId = Guid.NewGuid(),
            ParentId = Guid.NewGuid(),
            Type = JobType.TimeJob,
            FunctionName = "SendEmail",
            ContractVersion = "schema-2",
            CorrelationId = "business-root",
            CausationId = "direct-cause",
            TenantId = "tenant-7",
            CachedPriority = JobPriority.High,
            Retries = 3,
            RunCondition = RunCondition.OnFailure,
        };

        // when
        using var activity = instrumentation.StartJobActivity("job.execute", context);

        // then
        activity.Should().NotBeNull();
        activity!.GetTagItem("headless.job.id").Should().Be(context.JobId.ToString());
        activity.GetTagItem("headless.job.type").Should().Be(context.Type.ToString());
        activity.GetTagItem("headless.job.function").Should().Be(context.FunctionName);
        activity.GetTagItem("headless.job.contract_version").Should().Be("schema-2");
        activity.GetTagItem("headless.job.correlation_id").Should().Be("business-root");
        activity.GetTagItem("headless.job.causation_id").Should().Be("direct-cause");
        activity.GetTagItem("tenant.id").Should().Be("tenant-7");
        activity.GetTagItem("headless.job.tenant_id").Should().BeNull();
        activity.GetTagItem("headless.job.priority").Should().Be(context.CachedPriority.ToString());
        activity.GetTagItem("headless.job.machine").Should().Be(StubOwnerIdentity.Owner);
        activity.GetTagItem("headless.job.retry_count").Should().Be(context.Retries);
        activity.GetTagItem("headless.job.parent_id").Should().Be(context.ParentId!.Value.ToString());
        activity.GetTagItem("headless.job.run_condition").Should().Be(context.RunCondition.ToString());
    }

    [Fact]
    public void start_job_activity_uses_configured_tenant_attribute_and_honors_the_trace_switch()
    {
        // given
        var renamed = new LoggerInstrumentation(
            Substitute.For<ILogger<LoggerInstrumentation>>(),
            new StubOwnerIdentity(),
            Options.Create(new TenantTelemetryOptions { AttributeName = "app.tenant" })
        );
        var disabled = new LoggerInstrumentation(
            Substitute.For<ILogger<LoggerInstrumentation>>(),
            new StubOwnerIdentity(),
            Options.Create(new TenantTelemetryOptions { EnrichTraces = false })
        );
        using var listener = _StartListener();
        var context = new JobExecutionState
        {
            JobId = Guid.NewGuid(),
            FunctionName = "SendEmail",
            TenantId = "tenant-7",
        };

        // when
        using var renamedActivity = renamed.StartJobActivity("job.execute", context);
        using var disabledActivity = disabled.StartJobActivity("job.execute", context);

        // then
        renamedActivity!.GetTagItem("app.tenant").Should().Be("tenant-7");
        renamedActivity.GetTagItem("tenant.id").Should().BeNull();
        disabledActivity!.GetTagItem("tenant.id").Should().BeNull();
    }

    [Fact]
    public void start_job_activity_omits_run_condition_tag_for_cron_occurrences()
    {
        // given — the run_condition tag only applies to time jobs (a cron occurrence has no parent-relative
        // run condition), mirroring the pre-unification OpenTelemetryInstrumentation carve-out.
        var instrumentation = new LoggerInstrumentation(
            Substitute.For<ILogger<LoggerInstrumentation>>(),
            new StubOwnerIdentity()
        );
        using var listener = _StartListener();

        var context = new JobExecutionState
        {
            JobId = Guid.NewGuid(),
            Type = JobType.CronJobOccurrence,
            FunctionName = "SendDigest",
        };

        // when
        using var activity = instrumentation.StartJobActivity("job.execute", context);

        // then
        activity.Should().NotBeNull();
        activity!.GetTagItem("headless.job.run_condition").Should().BeNull();
        activity.GetTagItem("headless.job.parent_id").Should().BeNull();
    }

    [Fact]
    public void log_job_started_logs_even_without_a_listener()
    {
        // given
        var logger = Substitute.For<ILogger<LoggerInstrumentation>>();
        logger.IsEnabled(Arg.Any<LogLevel>()).Returns(true);
        var instrumentation = new LoggerInstrumentation(logger, new StubOwnerIdentity());

        // when
        instrumentation.LogJobStarted(Guid.NewGuid(), "SendEmail", "TimeJob");

        // then
        logger
            .ReceivedCalls()
            .Should()
            .Contain(call =>
                call.GetMethodInfo().Name == "Log" && call.GetArguments().OfType<EventId>().Any(e => e.Id == 1001)
            );
    }

    [Fact]
    public void start_job_activity_starts_an_unlinked_root_when_the_stored_trace_parent_is_unreadable()
    {
        // given
        var instrumentation = new LoggerInstrumentation(
            Substitute.For<ILogger<LoggerInstrumentation>>(),
            new StubOwnerIdentity()
        );
        using var listener = _StartListener();
        var context = new JobExecutionState
        {
            JobId = Guid.NewGuid(),
            FunctionName = "SendEmail",
            TraceParent = "not-a-traceparent",
        };

        // when
        using var activity = instrumentation.StartJobActivity("job.execute", context);

        // then
        activity.Should().NotBeNull();
        activity!.Links.Should().BeEmpty();
        activity.ParentSpanId.Should().Be(default(ActivitySpanId));
    }

    [Fact]
    public void log_job_failed_sets_error_status_and_exception_tags_when_listener_is_attached()
    {
        // given
        var instrumentation = new LoggerInstrumentation(
            Substitute.For<ILogger<LoggerInstrumentation>>(),
            new StubOwnerIdentity()
        );
        var activities = new ConcurrentBag<Activity>();
        using var listener = _StartListener(activities.Add);
        var jobId = Guid.NewGuid();
        var exception = new InvalidOperationException("boom");

        // when
        instrumentation.LogJobFailed(jobId, "SendEmail", exception, retryCount: 2);

        // then
        var activity = activities.Should().ContainSingle(a => a.OperationName == "job.fail").Subject;
        activity.Status.Should().Be(ActivityStatusCode.Error);
        activity.GetTagItem("headless.job.retry_count").Should().Be(2);
        activity.GetTagItem("exception.type").Should().Be(nameof(InvalidOperationException));
        activity.GetTagItem("exception.message").Should().Be("boom");
    }

    [Fact]
    public void log_job_failed_bounds_a_huge_exception_message_on_the_span()
    {
        // given
        var instrumentation = new LoggerInstrumentation(
            Substitute.For<ILogger<LoggerInstrumentation>>(),
            new StubOwnerIdentity()
        );
        var activities = new ConcurrentBag<Activity>();
        using var listener = _StartListener(activities.Add);
        var exception = new InvalidOperationException(new string('x', 1024 * 1024));

        // when
        instrumentation.LogJobFailed(Guid.NewGuid(), "SendEmail", exception, retryCount: 0);

        // then
        var activity = activities.Should().ContainSingle(a => a.OperationName == "job.fail").Subject;
        var message = activity.GetTagItem("exception.message").Should().BeOfType<string>().Subject;
        message.Should().HaveLength(JobExceptionText.TagMaxLength).And.EndWith(JobExceptionText.TruncationMarker);
        activity.StatusDescription.Should().HaveLength(JobExceptionText.TagMaxLength);
    }

    [Fact]
    public void log_job_failed_leaves_the_dispatch_frames_out_of_the_stack_tag()
    {
        // given
        var instrumentation = new LoggerInstrumentation(
            Substitute.For<ILogger<LoggerInstrumentation>>(),
            new StubOwnerIdentity()
        );
        var activities = new ConcurrentBag<Activity>();
        using var listener = _StartListener(activities.Add);
        var exception = new TracedException(
            "   at Shop.ShipOrder.ExecuteAsync()" + Environment.NewLine + "   at Headless.Jobs.JobsThreadPool.Run()"
        );
        var jobId = Guid.NewGuid();

        // when
        instrumentation.LogJobFailed(jobId, "SendEmail", exception, retryCount: 0);

        // then
        var activity = activities
            .Should()
            .ContainSingle(a => Equals(a.GetTagItem("headless.job.id"), jobId.ToString()))
            .Subject;
        activity.GetTagItem("exception.stacktrace").Should().Be("   at Shop.ShipOrder.ExecuteAsync()");
    }

    private sealed class TracedException(string stackTrace) : Exception("boom")
    {
        public override string StackTrace => stackTrace;
    }

    private static ActivityListener _StartListener(Action<Activity>? onStopped = null)
    {
        var listener = new ActivityListener
        {
            ShouldListenTo = source => string.Equals(source.Name, JobsDiagnostics.SourceName, StringComparison.Ordinal),
            Sample = static (ref _) => ActivitySamplingResult.AllData,
            ActivityStopped = onStopped,
        };

        ActivitySource.AddActivityListener(listener);

        return listener;
    }

    private sealed class StubOwnerIdentity : IJobsOwnerIdentity
    {
        public const string Owner = "test-node@1";

        public string DisplayOwner => Owner;

        public CancellationToken MembershipLostToken => CancellationToken.None;

        public CancellationToken GetMembershipLostToken(string? claimOwner) => MembershipLostToken;

        public ValueTask<bool> WaitForMembershipAsync(CancellationToken cancellationToken) =>
            ValueTask.FromResult(false);

        public bool TryGetStampOwner([NotNullWhen(true)] out string? owner)
        {
            owner = Owner;

            return true;
        }
    }
}
