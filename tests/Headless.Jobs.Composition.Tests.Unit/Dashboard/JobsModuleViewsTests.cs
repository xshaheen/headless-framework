// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Runtime.CompilerServices;
using System.Text.Json;
using Headless.Jobs;
using Headless.Testing.Tests;

namespace Tests.Dashboard;

/// <summary>
/// The exception a run and an attempt show: the executor stores a failure as JSON (the outer type and message, then its
/// frames and every inner exception), and the dashboard reads it back as text, never as the stored JSON.
/// </summary>
public sealed class JobsModuleViewsTests : TestBase
{
    private const string _Message = "Chain step 'charge card' failed on purpose.";
    private const string _InnerMessage = "The gateway did not answer.";

    private static readonly string _Stored = ExceptionDetailClassForSerialization.Serialize(_Thrown());

    [Fact]
    public void should_show_the_type_message_and_full_stack_of_a_run_when_its_exception_is_stored_as_json()
    {
        // when
        var view = JobsRunView.From(_Run(_Stored));

        // then
        view.ExceptionType.Should().Be(typeof(InvalidOperationException).FullName);
        view.ExceptionMessage.Should().Be(_Message);
        view.ExceptionStack.Should().Contain($"{nameof(JobsModuleViewsTests)}.{nameof(_Charge)}");
        view.ExceptionStack.Should().Contain($"{nameof(TimeoutException)}: {_InnerMessage}");
        view.ExceptionStack.Should().Contain($"{nameof(JobsModuleViewsTests)}.{nameof(_Gateway)}");
    }

    [Fact]
    public void should_show_the_type_message_and_full_stack_of_an_attempt_when_its_exception_is_stored_as_json()
    {
        // when
        var view = JobsAttemptView.From(new TimeJobAttemptEntity { Number = 1, ExceptionMessage = _Stored });

        // then
        view.ExceptionType.Should().Be(typeof(InvalidOperationException).FullName);
        view.ExceptionMessage.Should().Be(_Message);
        view.ExceptionStack.Should().Contain($"{nameof(TimeoutException)}: {_InnerMessage}");
    }

    [Fact]
    public void should_show_only_the_message_of_a_compensation_when_its_exception_is_stored_as_json_and_keep_plain_text()
    {
        var now = new DateTimeOffset(2026, 11, 5, 10, 0, 0, TimeSpan.Zero);
        var workflowId = Guid.NewGuid();
        var jsonItem = new JobWorkflowCompensationItem
        {
            WorkflowId = workflowId,
            DescriptorId = Guid.NewGuid(),
            StepId = Guid.NewGuid(),
            UndoJobId = Guid.NewGuid(),
            Ordinal = 1,
            IsStatic = true,
            IsArmed = true,
            Function = "orders.refund",
            ContractVersion = "1",
            State = JobCompensationDescriptorState.Scheduled,
            UndoStatus = JobStatus.Failed,
            Retries = 1,
            ExceptionMessage = _Stored,
            CreatedAt = now,
        };
        var plainItem = new JobWorkflowCompensationItem
        {
            WorkflowId = workflowId,
            DescriptorId = Guid.NewGuid(),
            StepId = Guid.NewGuid(),
            UndoJobId = Guid.NewGuid(),
            Ordinal = 2,
            IsStatic = true,
            IsArmed = true,
            Function = "orders.refund",
            ContractVersion = "1",
            State = JobCompensationDescriptorState.Scheduled,
            UndoStatus = JobStatus.Failed,
            Retries = 1,
            ExceptionMessage = "Lease lapsed while running!",
            CreatedAt = now,
        };

        var fromJson = JobsWorkflowCompensationView.From(jsonItem);
        var fromPlain = JobsWorkflowCompensationView.From(plainItem);

        fromJson.ExceptionMessage.Should().Be(_Message);
        fromPlain.ExceptionMessage.Should().Be("Lease lapsed while running!");
    }

    [Theory]
    [InlineData("Lease lapsed while running!")]
    [InlineData("{ not json")]
    public void should_show_the_stored_text_as_the_message_when_it_is_not_an_exception_json(string stored)
    {
        // when
        var view = JobsRunView.From(_Run(stored));

        // then
        view.ExceptionType.Should().BeNull();
        view.ExceptionMessage.Should().Be(stored);
        view.ExceptionStack.Should().BeNull();
    }

    [Fact]
    public void should_show_no_exception_when_none_is_stored()
    {
        // when
        var view = JobsRunView.From(_Run(null));

        // then
        view.ExceptionType.Should().BeNull();
        view.ExceptionMessage.Should().BeNull();
        view.ExceptionStack.Should().BeNull();
    }

    [Fact]
    public void should_expose_culture_and_ui_culture_on_run_and_cron_views()
    {
        var run = new JobRunSummary
        {
            Kind = JobRunKind.TimeJob,
            Id = Guid.NewGuid(),
            Function = "billing.charge",
            Status = JobStatus.Succeeded,
            Culture = "fr-FR",
            UICulture = "ar-EG",
        };
        var cronJob = new CronJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "billing.daily",
            Expression = "0 0 * * * *",
            Culture = "de-DE",
            UICulture = "en-GB",
        };

        var runView = JobsRunView.From(run);
        var cronView = JobsCronJobView.From(cronJob, preview: null, nextFires: [], lastRun: null);

        runView.Culture.Should().Be("fr-FR");
        runView.UICulture.Should().Be("ar-EG");
        cronView.Culture.Should().Be("de-DE");
        cronView.UICulture.Should().Be("en-GB");
    }

    [Fact]
    public void should_omit_next_fires_from_a_cron_job_change_projection()
    {
        var now = new DateTimeOffset(2026, 11, 5, 10, 0, 0, TimeSpan.Zero);
        var cronJob = new CronJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "reports.nightly",
            Expression = "0 0 * * * *",
            NextDueAt = now.AddHours(1),
            ChangedAt = now,
        };
        var preview = new CronSchedulePreview(
            [now.AddHours(1), now.AddHours(2)],
            "Every hour",
            ValidationMessage: null
        );

        var change = JobsViews.Change("jobs", cronJob, preview);

        change.Projection.Should().NotBeNull();
        change.Projection!.Value.TryGetProperty("nextFires", out _).Should().BeFalse();
        change.Projection.Value.TryGetProperty("lastRun", out _).Should().BeFalse();
    }

    [Fact]
    public void should_serialize_distinct_decision_path_and_selected_decision_path_fields()
    {
        var nestedDecider = new JobRunSummary
        {
            Kind = JobRunKind.TimeJob,
            Id = Guid.NewGuid(),
            Function = "orders.route",
            Status = JobStatus.Succeeded,
            DecisionPath = "manual  review",
            SelectedDecisionPath = "escalate  tier",
        };
        var plainRun = new JobRunSummary
        {
            Kind = JobRunKind.TimeJob,
            Id = Guid.NewGuid(),
            Function = "orders.ship",
            Status = JobStatus.Succeeded,
        };

        var deciderJson = JsonSerializer.Serialize(
            JobsRunView.From(nestedDecider),
            JobsDashboardJsonContext.Default.JobsRunView
        );
        using var deciderDoc = JsonDocument.Parse(deciderJson);
        deciderDoc.RootElement.GetProperty("decisionPath").GetString().Should().Be("manual  review");
        deciderDoc.RootElement.GetProperty("selectedDecisionPath").GetString().Should().Be("escalate  tier");

        var plainJson = JsonSerializer.Serialize(
            JobsRunView.From(plainRun),
            JobsDashboardJsonContext.Default.JobsRunView
        );
        using var plainDoc = JsonDocument.Parse(plainJson);
        plainDoc.RootElement.TryGetProperty("decisionPath", out _).Should().BeFalse();
        plainDoc.RootElement.TryGetProperty("selectedDecisionPath", out _).Should().BeFalse();
        plainDoc.RootElement.TryGetProperty("signalName", out _).Should().BeFalse();
        plainDoc.RootElement.TryGetProperty("waitOutcome", out _).Should().BeFalse();
    }

    [Theory]
    [InlineData(JobStatus.Idle, false, null, "Reserved")]
    [InlineData(JobStatus.Idle, true, null, "Armed")]
    [InlineData(JobStatus.Succeeded, true, null, "Delivered")]
    [InlineData(JobStatus.Failed, true, JobFailureFingerprints.WaitTimedOut, "Timed out")]
    [InlineData(JobStatus.Cancelled, true, null, "Cancelled")]
    [InlineData(JobStatus.Skipped, false, null, "Skipped")]
    public void should_expose_wait_fields_and_derive_wait_outcome_on_run_views(
        JobStatus status,
        bool isArmed,
        string? fingerprint,
        string expectedOutcome
    )
    {
        var armedAt = isArmed ? new DateTimeOffset(2026, 12, 22, 10, 0, 0, TimeSpan.Zero) : (DateTimeOffset?)null;
        var run = new JobRunSummary
        {
            Kind = JobRunKind.TimeJob,
            Id = Guid.NewGuid(),
            Function = JobContract.WorkflowWaitFunction,
            Status = status,
            SignalName = "orders.payment.captured",
            SignalOccurrence = "order-42",
            WaitArmedAt = armedAt,
            FailureFingerprint = fingerprint,
        };

        var view = JobsRunView.From(run);
        view.SignalName.Should().Be("orders.payment.captured");
        view.SignalOccurrence.Should().Be("order-42");
        view.WaitArmedAt.Should().Be(armedAt);
        view.WaitOutcome.Should().Be(expectedOutcome);

        var json = JsonSerializer.Serialize(view, JobsDashboardJsonContext.Default.JobsRunView);
        using var doc = JsonDocument.Parse(json);
        doc.RootElement.GetProperty("signalName").GetString().Should().Be("orders.payment.captured");
        doc.RootElement.GetProperty("signalOccurrence").GetString().Should().Be("order-42");
        doc.RootElement.GetProperty("waitOutcome").GetString().Should().Be(expectedOutcome);
    }

    [Fact]
    public void should_serialize_unmatched_signal_reply_view_without_payload()
    {
        var now = new DateTimeOffset(2026, 12, 22, 10, 0, 0, TimeSpan.Zero);
        var reply = new JobUnmatchedSignalReply
        {
            SignalName = "orders.payment.captured",
            Occurrence = "order-99",
            TenantId = "tenant-a",
            Version = "v1",
            ReceivedAt = now,
            ExpiresAt = now.AddHours(24),
        };

        var view = JobsUnmatchedSignalView.From(reply);
        var json = JsonSerializer.Serialize(view, JobsDashboardJsonContext.Default.JobsUnmatchedSignalView);
        using var doc = JsonDocument.Parse(json);
        doc.RootElement.GetProperty("signalName").GetString().Should().Be("orders.payment.captured");
        doc.RootElement.GetProperty("occurrence").GetString().Should().Be("order-99");
        doc.RootElement.GetProperty("tenantId").GetString().Should().Be("tenant-a");
        doc.RootElement.GetProperty("version").GetString().Should().Be("v1");
        doc.RootElement.TryGetProperty("payload", out _).Should().BeFalse();
        doc.RootElement.TryGetProperty("pendingPayload", out _).Should().BeFalse();
    }

    private static Exception _Thrown()
    {
        try
        {
            _Charge();
        }
        catch (InvalidOperationException exception)
        {
            return exception;
        }

        throw new InvalidOperationException("The charge was expected to throw.");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void _Charge()
    {
        try
        {
            _Gateway();
        }
        catch (TimeoutException exception)
        {
            throw new InvalidOperationException(_Message, exception);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void _Gateway() => throw new TimeoutException(_InnerMessage);

    private static JobRunSummary _Run(string? exception) =>
        new()
        {
            Kind = JobRunKind.TimeJob,
            Id = Guid.NewGuid(),
            Function = "billing.charge",
            Status = JobStatus.Failed,
            ExceptionMessage = exception,
        };
}
