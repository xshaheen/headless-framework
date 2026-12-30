// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Dashboard;
using Headless.Hosting;
using Microsoft.Extensions.Logging;

namespace Headless.Jobs;

/// <summary>
/// The Jobs module's commands: Requeue, Cancel, and Delete on a run, which also run over a filter as Operations; Edit,
/// Duplicate, and Force delete on a time job; and Run now, Pause, Resume, Edit schedule, and Delete on a cron job.
/// Every answer comes from <see cref="JobsRules"/>.
/// </summary>
/// <remarks>
/// The shell enforces each command's permission, confirmation, reason, and argument schema before this class runs, so
/// this class re-checks the rules against the stored row, applies the command, and publishes the rows it changed to
/// this node's streams. A call on one object that the rules refuse changes nothing and answers with the refusal, which
/// the shell returns as <c>409</c>.
/// </remarks>
internal sealed class JobsCommands(
    string moduleId,
    IJobsDashboardReader reader,
    IJobsDashboardWriter writer,
    IJobsHostScheduler scheduler,
    JobsChangePublisher publisher,
    TimeProvider timeProvider,
    JobsForwarding? forwarding = null,
    ILogger<JobsCommands>? logger = null,
    ILogTextMasker? textMasker = null
)
{
    public const string ExpressionArgument = "expression";
    public const string TimeZoneArgument = "timeZoneId";
    public const string SchedulePolicyArgument = "schedulePolicyName";
    public const string ScheduledAtArgument = "scheduledAt";
    public const string RequestArgument = "request";
    public const string RetriesArgument = "retries";
    public const string RetryDelaysArgument = "retryDelaySeconds";
    public const string ExpectedRevisionArgument = "expectedRevision";
    public const string CompensationJobIdArgument = "compensationJobId";

    /// <summary>The longest request JSON, in characters, an edit or a create call accepts.</summary>
    public const int MaxRequestLength = 65_536;

    /// <summary>The most retries an edit or a create call sets.</summary>
    public const int MaxRetries = 100;

    /// <summary>What the operator log records in place of an Operation's correlation id.</summary>
    public const string RedactedCorrelationId = "(redacted)";

    private const string _MarkSeparator = ":";

    private readonly string _moduleId = Argument.IsNotNullOrWhiteSpace(moduleId);
    private readonly IJobsDashboardReader _reader = Argument.IsNotNull(reader);
    private readonly IJobsDashboardWriter _writer = Argument.IsNotNull(writer);
    private readonly IJobsHostScheduler _scheduler = Argument.IsNotNull(scheduler);
    private readonly JobsChangePublisher _publisher = Argument.IsNotNull(publisher);
    private readonly TimeProvider _timeProvider = Argument.IsNotNull(timeProvider);
    private readonly JobsForwarding? _forwarding = forwarding;

    public string RequeueId => _moduleId + ".requeue";

    public string CancelId => _moduleId + ".cancel";

    public string DeleteId => _moduleId + ".delete";

    public string RunNowId => _moduleId + ".run-now";

    public string PauseId => _moduleId + ".pause";

    public string ResumeId => _moduleId + ".resume";

    public string EditCronId => _moduleId + ".edit-cron";

    public string EditId => _moduleId + ".edit";

    public string DuplicateId => _moduleId + ".duplicate";

    public string ForceDeleteId => _moduleId + ".force-delete";

    public string DeleteCronId => _moduleId + ".delete-cron";

    public string DeleteSchedulePolicyId => _moduleId + ".delete-schedule-policy";

    public string StopSchedulerId => _moduleId + ".stop-scheduler";

    public string StartSchedulerId => _moduleId + ".start-scheduler";

    public string ResumeCompensationId => _moduleId + ".resume-compensation";

    public string SkipCompensationId => _moduleId + ".skip-compensation";

    public string ResolveWorkflowId => _moduleId + ".resolve-workflow";

    public string RetryWorkflowId => _moduleId + ".retry-workflow";

    public IReadOnlyList<DashboardCommand> Commands =>
        field ??= [
            new()
            {
                Id = RequeueId,
                Label = "Requeue",
                ObjectKind = JobsViews.RunKind,
                Confirmation = DashboardConfirmation.Confirm,
                RequiresReason = true,
            },
            new()
            {
                Id = CancelId,
                Label = "Cancel",
                ObjectKind = JobsViews.RunKind,
                Confirmation = DashboardConfirmation.Confirm,
                RequiresReason = true,
            },
            new()
            {
                Id = DeleteId,
                Label = "Delete",
                ObjectKind = JobsViews.RunKind,
                Confirmation = DashboardConfirmation.Confirm,
                RequiresReason = true,
            },
            new()
            {
                Id = RunNowId,
                Label = "Run now",
                ObjectKind = JobsViews.CronJobKind,
            },
            new()
            {
                Id = PauseId,
                Label = "Pause",
                ObjectKind = JobsViews.CronJobKind,
                InverseCommandId = ResumeId,
            },
            new()
            {
                Id = ResumeId,
                Label = "Resume",
                ObjectKind = JobsViews.CronJobKind,
                InverseCommandId = PauseId,
            },
            new()
            {
                Id = EditCronId,
                Label = "Edit schedule",
                ObjectKind = JobsViews.CronJobKind,
                Arguments =
                [
                    new()
                    {
                        Name = ExpressionArgument,
                        Label = "Expression",
                        Kind = DashboardArgumentKind.Text,
                        Required = true,
                        MaxLength = 200,
                    },
                    new()
                    {
                        Name = TimeZoneArgument,
                        Label = "Time zone",
                        Kind = DashboardArgumentKind.Text,
                        MaxLength = 100,
                    },
                    new()
                    {
                        Name = SchedulePolicyArgument,
                        Label = "Schedule policy",
                        Kind = DashboardArgumentKind.Text,
                        MaxLength = 200,
                    },
                ],
            },
            // Every argument is optional: one the operator leaves out keeps its stored value. The due time has no
            // floor, because a form filled from a job already due would refuse its own unchanged value.
            new()
            {
                Id = EditId,
                Label = "Edit",
                ObjectKind = JobsViews.RunKind,
                Confirmation = DashboardConfirmation.Confirm,
                RequiresReason = true,
                Arguments =
                [
                    new()
                    {
                        Name = ScheduledAtArgument,
                        Label = "Scheduled at",
                        Kind = DashboardArgumentKind.DateTime,
                    },
                    new()
                    {
                        Name = RequestArgument,
                        Label = "Request",
                        Kind = DashboardArgumentKind.Json,
                        MaxLength = MaxRequestLength,
                    },
                    new()
                    {
                        Name = RetriesArgument,
                        Label = "Retries",
                        Kind = DashboardArgumentKind.WholeNumber,
                        Minimum = 0,
                        Maximum = MaxRetries,
                    },
                    new()
                    {
                        Name = RetryDelaysArgument,
                        Label = "Retry delays (seconds)",
                        Kind = DashboardArgumentKind.Json,
                        MaxLength = 2000,
                    },
                ],
            },
            // The server copies the request, so the operator only chooses when the copy runs; none means now.
            new()
            {
                Id = DuplicateId,
                Label = "Duplicate",
                ObjectKind = JobsViews.RunKind,
                Confirmation = DashboardConfirmation.Confirm,
                RequiresReason = true,
                Arguments =
                [
                    new()
                    {
                        Name = ScheduledAtArgument,
                        Label = "Scheduled at",
                        Kind = DashboardArgumentKind.DateTime,
                        NotBeforeNow = true,
                    },
                ],
            },
            new()
            {
                Id = ForceDeleteId,
                Label = "Force delete",
                ObjectKind = JobsViews.RunKind,
                Confirmation = DashboardConfirmation.Confirm,
                RequiresReason = true,
            },
            new()
            {
                Id = DeleteCronId,
                Label = "Delete",
                ObjectKind = JobsViews.CronJobKind,
                Confirmation = DashboardConfirmation.Confirm,
                RequiresReason = true,
            },
            new()
            {
                Id = DeleteSchedulePolicyId,
                Label = "Delete",
                ObjectKind = JobsViews.SchedulePolicyKind,
                Confirmation = DashboardConfirmation.Confirm,
                RequiresReason = true,
            },
            new()
            {
                Id = StopSchedulerId,
                Label = "Stop scheduler",
                ObjectKind = JobsViews.NodeKind,
                Confirmation = DashboardConfirmation.Confirm,
                RequiresReason = true,
                InverseCommandId = StartSchedulerId,
            },
            new()
            {
                Id = StartSchedulerId,
                Label = "Start scheduler",
                ObjectKind = JobsViews.NodeKind,
                Confirmation = DashboardConfirmation.Confirm,
                RequiresReason = true,
                InverseCommandId = StopSchedulerId,
            },
            new()
            {
                Id = ResumeCompensationId,
                Label = "Resume compensation",
                ObjectKind = JobsViews.WorkflowKind,
                Confirmation = DashboardConfirmation.Confirm,
                RequiresReason = true,
                Arguments =
                [
                    new()
                    {
                        Name = ExpectedRevisionArgument,
                        Label = "Expected revision",
                        Kind = DashboardArgumentKind.WholeNumber,
                        Required = true,
                        Minimum = 1,
                    },
                ],
            },
            new()
            {
                Id = SkipCompensationId,
                Label = "Skip compensation",
                ObjectKind = JobsViews.WorkflowKind,
                Confirmation = DashboardConfirmation.Confirm,
                RequiresReason = true,
                Arguments =
                [
                    new()
                    {
                        Name = ExpectedRevisionArgument,
                        Label = "Expected revision",
                        Kind = DashboardArgumentKind.WholeNumber,
                        Required = true,
                        Minimum = 1,
                    },
                    new()
                    {
                        Name = CompensationJobIdArgument,
                        Label = "Compensation job ID",
                        Kind = DashboardArgumentKind.Text,
                        Required = true,
                        MaxLength = 64,
                    },
                ],
            },
            new()
            {
                Id = ResolveWorkflowId,
                Label = "Resolve workflow",
                ObjectKind = JobsViews.WorkflowKind,
                Confirmation = DashboardConfirmation.Confirm,
                RequiresReason = true,
                Arguments =
                [
                    new()
                    {
                        Name = ExpectedRevisionArgument,
                        Label = "Expected revision",
                        Kind = DashboardArgumentKind.WholeNumber,
                        Required = true,
                        Minimum = 1,
                    },
                ],
            },
            new()
            {
                Id = RetryWorkflowId,
                Label = "Retry workflow",
                ObjectKind = JobsViews.WorkflowKind,
                Confirmation = DashboardConfirmation.Confirm,
                RequiresReason = true,
                Arguments =
                [
                    new()
                    {
                        Name = ExpectedRevisionArgument,
                        Label = "Expected revision",
                        Kind = DashboardArgumentKind.WholeNumber,
                        Required = true,
                        Minimum = 1,
                    },
                ],
            },
        ];

    public async Task<IReadOnlyList<DashboardCommandAvailability>> GetAllowedAsync(
        DashboardAllowedCommandsRequest request,
        CancellationToken cancellationToken
    )
    {
        var targets = request.Targets;
        var answers = new List<DashboardCommandAvailability>(targets.Count * 6);

        foreach (var target in targets)
        {
            if (!string.Equals(target.Module, _moduleId, StringComparison.Ordinal))
            {
                continue;
            }

            if (string.Equals(target.Kind, JobsViews.RunKind, StringComparison.Ordinal))
            {
                var refusals = await _RunRefusalsAsync(target.Id, cancellationToken).ConfigureAwait(false);
                answers.Add(_Answer(target, RequeueId, refusals.Requeue));
                answers.Add(_Answer(target, CancelId, refusals.Cancel));
                answers.Add(_Answer(target, DeleteId, refusals.Delete));
                answers.Add(_Answer(target, EditId, refusals.Edit));
                answers.Add(_Answer(target, DuplicateId, refusals.Duplicate));
                answers.Add(_Answer(target, ForceDeleteId, refusals.ForceDelete));
            }
            else if (string.Equals(target.Kind, JobsViews.CronJobKind, StringComparison.Ordinal))
            {
                var (runNow, pause, resume, edit, delete) = await _CronRefusalsAsync(target.Id, cancellationToken)
                    .ConfigureAwait(false);
                answers.Add(_Answer(target, RunNowId, runNow));
                answers.Add(_Answer(target, PauseId, pause));
                answers.Add(_Answer(target, ResumeId, resume));
                answers.Add(_Answer(target, EditCronId, edit));
                answers.Add(_Answer(target, DeleteCronId, delete));
            }
            else if (string.Equals(target.Kind, JobsViews.SchedulePolicyKind, StringComparison.Ordinal))
            {
                var refusal = await _SchedulePolicyRefusalAsync(target.Id, cancellationToken).ConfigureAwait(false);
                answers.Add(_Answer(target, DeleteSchedulePolicyId, refusal));
            }
            else if (string.Equals(target.Kind, JobsViews.NodeKind, StringComparison.Ordinal))
            {
                var (stop, start) = await _NodeRefusalsAsync(target.Id, request.User, cancellationToken)
                    .ConfigureAwait(false);
                answers.Add(_Answer(target, StopSchedulerId, stop));
                answers.Add(_Answer(target, StartSchedulerId, start));
            }
            else if (string.Equals(target.Kind, JobsViews.WorkflowKind, StringComparison.Ordinal))
            {
                var (resume, skip, resolve, retry) = await _WorkflowRefusalsAsync(target.Id, cancellationToken)
                    .ConfigureAwait(false);
                answers.Add(_Answer(target, ResumeCompensationId, resume));
                answers.Add(_Answer(target, SkipCompensationId, skip));
                answers.Add(_Answer(target, ResolveWorkflowId, resolve));
                answers.Add(_Answer(target, RetryWorkflowId, retry));
            }
        }

        return answers;
    }

    public async Task<DashboardCommandResult> ExecuteAsync(
        DashboardCommandRequest request,
        CancellationToken cancellationToken
    )
    {
        var rows = new List<DashboardRowResult>(request.Ids.Count);

        foreach (var id in request.Ids)
        {
            var (row, refused) = await _TryApplyAsync(request, id, cancellationToken).ConfigureAwait(false);

            // A call on one object the rules refuse answers as a refusal: nothing changed, and the caller learns why.
            if (refused && request.Ids.Count == 1)
            {
                return new DashboardCommandResult { Rows = [row], Refusal = row.Reason };
            }

            rows.Add(row);
        }

        return new DashboardCommandResult { Rows = rows };
    }

    /// <summary>
    /// Freezes a Requeue, Cancel, or Delete over a filter: the exact count up to one past the limit, a sample, and a
    /// mark carrying the store's latest change marker and the confirm time.
    /// </summary>
    /// <exception cref="ArgumentException">The command does not run over a filter, or the filter is malformed.</exception>
    public async Task<DashboardOperationScope> PrepareAsync(
        DashboardOperationScopeRequest request,
        CancellationToken cancellationToken
    )
    {
        var kind = _OperationKind(request.CommandId);
        var filter = _ParseFilter(request.Filter);
        var highWater = await _reader.GetLatestChangeMarkerAsync(cancellationToken).ConfigureAwait(false);
        var scope = new JobOperationScope
        {
            Kind = kind,
            Query = filter.ToQuery(),
            HighWaterMark = highWater ?? DateTimeOffset.MinValue,
            ConfirmedAt = _timeProvider.GetUtcNow(),
        };

        var count = await _reader
            .CountOperationScopeAsync(scope, request.CountLimit, cancellationToken)
            .ConfigureAwait(false);
        var first = await _reader
            .ReadOperationScopeAsync(scope, after: null, Math.Max(1, request.SampleSize), cancellationToken)
            .ConfigureAwait(false);
        var sample = new List<DashboardObject>(first.Targets.Count);

        foreach (var target in first.Targets)
        {
            if (await _reader.GetRunAsync(target.Id, cancellationToken).ConfigureAwait(false) is { } run)
            {
                sample.Add(JobsViews.ToObject(_moduleId, run));
            }
        }

        return new DashboardOperationScope
        {
            Count = count.Capped ? (long)request.CountLimit + 1 : count.Count,
            Sample = sample,
            HighWaterMark = _FormatMark(scope),
            LoggedFilter = _LoggedFilter(filter),
        };
    }

    /// <summary>
    /// Runs the next chunk of a frozen scope. Requeue and Delete write each row only while its change marker still
    /// equals the one the scope read returned, so a row an earlier chunk, a concurrent chunk on another node, or an
    /// earlier run of the Operation changed is skipped. Cancel applies its own rule per row, because a running row
    /// advances its marker as it reports progress, and a repeated cancel request changes nothing.
    /// </summary>
    /// <exception cref="ArgumentException">The mark or the cursor is not one this module returned.</exception>
    public async Task<DashboardOperationChunk> RunChunkAsync(
        DashboardOperationChunkRequest request,
        CancellationToken cancellationToken
    )
    {
        var kind = _OperationKind(request.CommandId);
        var (highWater, confirmedAt) = _ParseMark(request.HighWaterMark);
        JobOperationCursor? cursor = null;

        if (request.Cursor is { } value)
        {
            cursor = JobOperationCursor.TryParse(value, out var parsed)
                ? parsed
                : throw new ArgumentException($"'{value}' is not a Jobs Operation cursor.", nameof(request));
        }

        var scope = new JobOperationScope
        {
            Kind = kind,
            Query = _ParseFilter(request.Filter).ToQuery(),
            HighWaterMark = highWater,
            ConfirmedAt = confirmedAt,
        };

        var chunk = await _reader
            .ReadOperationScopeAsync(scope, cursor, request.ChunkSize, cancellationToken)
            .ConfigureAwait(false);
        var rows = new List<DashboardRowResult>(chunk.Targets.Count);

        foreach (var target in chunk.Targets)
        {
            rows.Add(await _TryApplyOperationAsync(kind, target, cancellationToken).ConfigureAwait(false));
        }

        return new DashboardOperationChunk { Rows = rows, NextCursor = chunk.Next?.ToString() };
    }

    private async Task<DashboardRowResult> _TryApplyOperationAsync(
        JobOperationKind kind,
        JobOperationTarget target,
        CancellationToken cancellationToken
    )
    {
        try
        {
            return await _ApplyOperationAsync(kind, target, cancellationToken).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // One row's failure is reported on that row, so the Operation runs on and the operator log counts only that row as failed.
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
#pragma warning restore CA1031
        {
            return _Failure(target.Id.ToString(), exception);
        }
    }

    private async Task<DashboardRowResult> _ApplyOperationAsync(
        JobOperationKind kind,
        JobOperationTarget target,
        CancellationToken cancellationToken
    )
    {
        var id = target.Id.ToString();
        var changeKind = _ChangeKind(target.Kind);

        switch (kind)
        {
            case JobOperationKind.Requeue:
            {
                var outcome = await _writer
                    .RequeueAsync(target.Kind, target.Id, target.ChangedAt, cancellationToken)
                    .ConfigureAwait(false);

                if (outcome != JobRequeueOutcome.Requeued)
                {
                    return _Skipped(id, _RequeueReason(outcome));
                }

                _publisher.Enqueue(changeKind, target.Id, affectsAttention: true);

                return _Done(id);
            }
            case JobOperationKind.Cancel:
            {
                if (!await _writer.CancelAsync(target.Id, cancellationToken).ConfigureAwait(false))
                {
                    return _Skipped(id, JobsRules.Finished);
                }

                _publisher.Enqueue(changeKind, target.Id, affectsAttention: true);

                return _Done(id);
            }
            default:
            {
                if (
                    !await _writer
                        .DeleteAsync(target.Kind, target.Id, target.ChangedAt, cancellationToken)
                        .ConfigureAwait(false)
                )
                {
                    return _Skipped(id, "Changed since the Operation was confirmed");
                }

                if (target.Kind == JobRunKind.TimeJob)
                {
                    _publisher.PublishTimeJobRemoved(target.Id);
                }
                else
                {
                    _publisher.PublishRemoved(changeKind, target.Id);
                }

                return _Done(id);
            }
        }
    }

    private async Task<(DashboardRowResult Row, bool Refused)> _TryApplyAsync(
        DashboardCommandRequest request,
        string id,
        CancellationToken cancellationToken
    )
    {
        try
        {
            return await _ApplyAsync(request, id, cancellationToken).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // One row's failure is reported on that row, so the rows before and after it keep their own outcome.
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
#pragma warning restore CA1031
        {
            // Not a refusal: the store may have written part of the change, so the call answers with the failure
            // instead of claiming that nothing changed.
            return (_Failure(id, exception), false);
        }
    }

    // Each handler loads the object its command acts on, then checks the rules and writes. An id no handler names still
    // loads the cron job first, so a cron job that is gone answers as gone before the command answers as unknown.
    private Task<(DashboardRowResult Row, bool Refused)> _ApplyAsync(
        DashboardCommandRequest request,
        string id,
        CancellationToken cancellationToken
    )
    {
        var command = request.CommandId;

        return Handlers.TryGetValue(command, out var handler)
            ? handler(request, id, cancellationToken)
            : _OnCronJobAsync(
                id,
                (_, _) => Task.FromResult((_Failed(id, $"Unknown command '{command}'"), true)),
                cancellationToken
            );
    }

    private IReadOnlyDictionary<
        string,
        Func<DashboardCommandRequest, string, CancellationToken, Task<(DashboardRowResult Row, bool Refused)>>
    > Handlers =>
        field ??= new Dictionary<
            string,
            Func<DashboardCommandRequest, string, CancellationToken, Task<(DashboardRowResult Row, bool Refused)>>
        >(StringComparer.Ordinal)
        {
            [RequeueId] = (_, id, cancellationToken) =>
                _OnRunAsync(id, (run, token) => _RequeueAsync(run, id, token), cancellationToken),
            [CancelId] = (_, id, cancellationToken) =>
                _OnRunAsync(id, (run, token) => _CancelAsync(run, id, token), cancellationToken),
            [DeleteId] = (_, id, cancellationToken) =>
                _OnRunAsync(id, (run, token) => _DeleteAsync(run, id, token), cancellationToken),
            [EditId] = (request, id, cancellationToken) =>
                _OnRunAsync(id, (run, token) => _EditAsync(request, run, id, token), cancellationToken),
            [DuplicateId] = (request, id, cancellationToken) =>
                _OnRunAsync(id, (run, token) => _DuplicateAsync(request, run, id, token), cancellationToken),
            [ForceDeleteId] = (_, id, cancellationToken) =>
                _OnRunAsync(id, (run, token) => _ForceDeleteAsync(run, id, token), cancellationToken),
            [RunNowId] = (_, id, cancellationToken) =>
                _OnCronJobAsync(id, (cronJob, token) => _RunNowAsync(cronJob, id, token), cancellationToken),
            [StopSchedulerId] = (request, id, cancellationToken) =>
                _ControlSchedulerAsync(request, id, stop: true, cancellationToken),
            [StartSchedulerId] = (request, id, cancellationToken) =>
                _ControlSchedulerAsync(request, id, stop: false, cancellationToken),
            [PauseId] = (_, id, cancellationToken) =>
                _OnCronJobAsync(id, (cronJob, token) => _PauseAsync(cronJob, id, token), cancellationToken),
            [ResumeId] = (_, id, cancellationToken) =>
                _OnCronJobAsync(id, (cronJob, token) => _ResumeAsync(cronJob, id, token), cancellationToken),
            [EditCronId] = (request, id, cancellationToken) =>
                _OnCronJobAsync(id, (cronJob, token) => _EditCronAsync(request, cronJob, id, token), cancellationToken),
            [DeleteCronId] = (_, id, cancellationToken) =>
                _OnCronJobAsync(id, (cronJob, token) => _DeleteCronJobAsync(cronJob, id, token), cancellationToken),
            [DeleteSchedulePolicyId] = (_, id, cancellationToken) => _DeleteSchedulePolicyAsync(id, cancellationToken),
            [ResumeCompensationId] = (request, id, cancellationToken) =>
                _ApplyWorkflowRepairAsync(
                    request,
                    id,
                    (wfId, repair, ct) => _writer.ResumeWorkflowCompensationAsync(wfId, repair, ct),
                    cancellationToken
                ),
            [SkipCompensationId] = (request, id, cancellationToken) =>
                _ApplySkipCompensationAsync(request, id, cancellationToken),
            [ResolveWorkflowId] = (request, id, cancellationToken) =>
                _ApplyWorkflowRepairAsync(
                    request,
                    id,
                    (wfId, repair, ct) => _writer.ResolveWorkflowAsync(wfId, repair, ct),
                    cancellationToken
                ),
            [RetryWorkflowId] = (request, id, cancellationToken) =>
                _ApplyWorkflowRepairAsync(
                    request,
                    id,
                    (wfId, repair, ct) => _writer.RetryWorkflowAsync(wfId, repair, ct),
                    cancellationToken,
                    "Workflow state or revision changed, or another run of its recurring definition started, before "
                        + "your retry was applied."
                ),
        };

    private async Task<(DashboardRowResult Row, bool Refused)> _OnRunAsync(
        string id,
        Func<JobRunSummary, CancellationToken, Task<(DashboardRowResult Row, bool Refused)>> apply,
        CancellationToken cancellationToken
    )
    {
        var run = Guid.TryParse(id, out var guid)
            ? await _reader.GetRunAsync(guid, cancellationToken).ConfigureAwait(false)
            : null;

        if (run is null)
        {
            return (_Skipped(id, JobsRules.RunGone), true);
        }

        return await apply(run, cancellationToken).ConfigureAwait(false);
    }

    private async Task<(DashboardRowResult Row, bool Refused)> _OnCronJobAsync(
        string id,
        Func<CronJobEntity, CancellationToken, Task<(DashboardRowResult Row, bool Refused)>> apply,
        CancellationToken cancellationToken
    )
    {
        var cronJob = Guid.TryParse(id, out var guid)
            ? await _reader.GetCronJobAsync(guid, cancellationToken).ConfigureAwait(false)
            : null;

        if (cronJob is null)
        {
            return (_Skipped(id, JobsRules.CronJobGone), true);
        }

        return await apply(cronJob, cancellationToken).ConfigureAwait(false);
    }

    private async Task<(DashboardRowResult Row, bool Refused)> _RequeueAsync(
        JobRunSummary run,
        string id,
        CancellationToken cancellationToken
    )
    {
        if (
            JobsRules.Requeue(run, await _IsChainMemberAsync(run, cancellationToken).ConfigureAwait(false)) is
            { } refusal
        )
        {
            return (_Skipped(id, refusal), true);
        }

        var outcome = await _writer
            .RequeueAsync(run.Kind, run.Id, expectedChangedAt: null, cancellationToken)
            .ConfigureAwait(false);

        if (outcome != JobRequeueOutcome.Requeued)
        {
            return (_Skipped(id, _RequeueReason(outcome)), true);
        }

        return await _RunChangedAsync(run, id, cancellationToken).ConfigureAwait(false);
    }

    private async Task<(DashboardRowResult Row, bool Refused)> _CancelAsync(
        JobRunSummary run,
        string id,
        CancellationToken cancellationToken
    )
    {
        if (JobsRules.Cancel(run) is { } refusal)
        {
            return (_Skipped(id, refusal), true);
        }

        if (!await _writer.CancelAsync(run.Id, cancellationToken).ConfigureAwait(false))
        {
            return (_Skipped(id, JobsRules.Finished), true);
        }

        return await _RunChangedAsync(run, id, cancellationToken).ConfigureAwait(false);
    }

    private async Task<(DashboardRowResult Row, bool Refused)> _DeleteAsync(
        JobRunSummary run,
        string id,
        CancellationToken cancellationToken
    )
    {
        var workflowStatus = await _GetWorkflowStatusAsync(run, cancellationToken).ConfigureAwait(false);

        if (JobsRules.Delete(run, workflowStatus) is { } refusal)
        {
            return (_Skipped(id, refusal), true);
        }

        if (!await _writer.DeleteAsync(run.Kind, run.Id, run.ChangedAt, cancellationToken).ConfigureAwait(false))
        {
            return (_Skipped(id, "Changed while deleting — try again"), true);
        }

        if (run.Kind == JobRunKind.TimeJob)
        {
            _publisher.PublishTimeJobRemoved(run.Id);
        }
        else
        {
            _publisher.PublishRemoved(_ChangeKind(run.Kind), run.Id);
        }

        return (_Done(id), false);
    }

    private async Task<(DashboardRowResult Row, bool Refused)> _RunChangedAsync(
        JobRunSummary run,
        string id,
        CancellationToken cancellationToken
    )
    {
        await _publisher
            .TryPublishAsync(_ChangeKind(run.Kind), run.Id, affectsAttention: true, cancellationToken)
            .ConfigureAwait(false);

        return (_Done(id), false);
    }

    private async Task<(DashboardRowResult Row, bool Refused)> _RunNowAsync(
        CronJobEntity cronJob,
        string id,
        CancellationToken cancellationToken
    )
    {
        var running = await _HasRunningOccurrenceAsync(cronJob, cancellationToken).ConfigureAwait(false);

        if (JobsRules.RunNow(cronJob, running) is { } refusal)
        {
            return (_Skipped(id, refusal), true);
        }

        if (cronJob.WorkflowTemplate is not null)
        {
            return await _RunWorkflowNowAsync(cronJob, id, cancellationToken).ConfigureAwait(false);
        }

        var occurrence = await _writer.RunCronJobNowAsync(cronJob.Id, cancellationToken).ConfigureAwait(false);
        await _publisher
            .TryPublishAsync(JobChangeKind.CronJobOccurrence, occurrence, affectsAttention: false, cancellationToken)
            .ConfigureAwait(false);

        return await _CronJobChangedAsync(cronJob, id, occurrence.ToString(), cancellationToken).ConfigureAwait(false);
    }

    private async Task<(DashboardRowResult Row, bool Refused)> _RunWorkflowNowAsync(
        CronJobEntity cronJob,
        string id,
        CancellationToken cancellationToken
    )
    {
        var started = await _writer.RunRecurringWorkflowNowAsync(cronJob.Id, cancellationToken).ConfigureAwait(false);

        // The store decides under the definition's lock, so it can refuse what the check above allowed.
        if (started.Outcome != RecurringWorkflowRunNowOutcome.Started)
        {
            var reason =
                started.Outcome == RecurringWorkflowRunNowOutcome.Overlap
                    ? JobsRules.OverlapForbidden
                    : JobsRules.DefinitionChanged;

            return (_Skipped(id, reason), true);
        }

        await _publisher
            .TryPublishAsync(
                JobChangeKind.CronJobOccurrence,
                started.OccurrenceId,
                affectsAttention: false,
                cancellationToken
            )
            .ConfigureAwait(false);
        await _publisher
            .TryPublishAsync(
                JobChangeKind.Workflow,
                started.WorkflowInstanceId,
                affectsAttention: false,
                cancellationToken
            )
            .ConfigureAwait(false);

        var (row, refused) = await _CronJobChangedAsync(cronJob, id, started.OccurrenceId.ToString(), cancellationToken)
            .ConfigureAwait(false);

        return (
            row with
            {
                Created = new ObjectRef
                {
                    Module = _moduleId,
                    Kind = JobsViews.WorkflowKind,
                    Id = started.WorkflowInstanceId.ToString("D"),
                },
            },
            refused
        );
    }

    private async Task<(DashboardRowResult Row, bool Refused)> _PauseAsync(
        CronJobEntity cronJob,
        string id,
        CancellationToken cancellationToken
    )
    {
        if (JobsRules.Pause(cronJob) is { } refusal)
        {
            return (_Skipped(id, refusal), true);
        }

        if (!await _writer.PauseCronJobAsync(cronJob.Id, cancellationToken).ConfigureAwait(false))
        {
            return (_Skipped(id, JobsRules.AlreadyPaused), true);
        }

        return await _CronJobChangedAsync(cronJob, id, done: null, cancellationToken).ConfigureAwait(false);
    }

    private async Task<(DashboardRowResult Row, bool Refused)> _ResumeAsync(
        CronJobEntity cronJob,
        string id,
        CancellationToken cancellationToken
    )
    {
        if (JobsRules.Resume(cronJob) is { } refusal)
        {
            return (_Skipped(id, refusal), true);
        }

        if (!await _writer.ResumeCronJobAsync(cronJob.Id, cancellationToken).ConfigureAwait(false))
        {
            return (_Skipped(id, JobsRules.NotPaused), true);
        }

        return await _CronJobChangedAsync(cronJob, id, done: null, cancellationToken).ConfigureAwait(false);
    }

    private async Task<(DashboardRowResult Row, bool Refused)> _EditCronAsync(
        DashboardCommandRequest request,
        CronJobEntity cronJob,
        string id,
        CancellationToken cancellationToken
    )
    {
        if (JobsRules.EditCron(cronJob) is { } refusal)
        {
            return (_Skipped(id, refusal), true);
        }

        var expression = _Text(request.Arguments, ExpressionArgument) ?? string.Empty;
        var rawZone = _Text(request.Arguments, TimeZoneArgument);
        var zone = string.IsNullOrWhiteSpace(rawZone) ? null : rawZone;
        // A call that does not name the argument keeps the stored policy; an empty value removes it.
        var rawPolicy = _Text(request.Arguments, SchedulePolicyArgument);
        var policyName =
            !request.Arguments.ContainsKey(SchedulePolicyArgument) ? cronJob.SchedulePolicyName
            : string.IsNullOrWhiteSpace(rawPolicy) ? null
            : rawPolicy;
        var preview = await _reader
            .PreviewAsync(
                expression,
                zone,
                _timeProvider.GetUtcNow(),
                count: 1,
                _reader.CreateScheduleCalendars(),
                policyName,
                cancellationToken
            )
            .ConfigureAwait(false);

        if (!preview.IsValid)
        {
            return (_Failed(id, preview.ValidationMessage!), true);
        }

        if (
            await _writer
                .UpdateCronScheduleAsync(cronJob.Id, expression, zone, policyName, cancellationToken)
                .ConfigureAwait(false) is
            { } error
        )
        {
            return (_Failed(id, error), true);
        }

        return await _CronJobChangedAsync(cronJob, id, done: null, cancellationToken).ConfigureAwait(false);
    }

    private async Task<(DashboardRowResult Row, bool Refused)> _CronJobChangedAsync(
        CronJobEntity cronJob,
        string id,
        string? done,
        CancellationToken cancellationToken
    )
    {
        await _publisher
            .TryPublishAsync(JobChangeKind.CronJob, cronJob.Id, affectsAttention: true, cancellationToken)
            .ConfigureAwait(false);

        return (
            new DashboardRowResult
            {
                Id = id,
                Outcome = DashboardRowOutcome.Done,
                Reason = done,
            },
            false
        );
    }

    private async Task<RunRefusals> _RunRefusalsAsync(string id, CancellationToken cancellationToken)
    {
        var run = Guid.TryParse(id, out var guid)
            ? await _reader.GetRunAsync(guid, cancellationToken).ConfigureAwait(false)
            : null;

        if (run is null)
        {
            return new RunRefusals(
                JobsRules.RunGone,
                JobsRules.RunGone,
                JobsRules.RunGone,
                JobsRules.RunGone,
                JobsRules.RunGone,
                JobsRules.RunGone
            );
        }

        var isChainMember = await _IsChainMemberAsync(run, cancellationToken).ConfigureAwait(false);
        var inChain = await _IsInChainAsync(run, cancellationToken).ConfigureAwait(false);
        var workflowStatus = await _GetWorkflowStatusAsync(run, cancellationToken).ConfigureAwait(false);

        return new RunRefusals(
            JobsRules.Requeue(run, isChainMember),
            JobsRules.Cancel(run),
            JobsRules.Delete(run, workflowStatus),
            JobsRules.Edit(run),
            _DuplicateRefusal(run, inChain),
            JobsRules.ForceDelete(run, inChain)
        );
    }

    private async Task<(
        string? RunNow,
        string? Pause,
        string? Resume,
        string? Edit,
        string? Delete
    )> _CronRefusalsAsync(string id, CancellationToken cancellationToken)
    {
        var cronJob = Guid.TryParse(id, out var guid)
            ? await _reader.GetCronJobAsync(guid, cancellationToken).ConfigureAwait(false)
            : null;

        if (cronJob is null)
        {
            return (
                JobsRules.CronJobGone,
                JobsRules.CronJobGone,
                JobsRules.CronJobGone,
                JobsRules.CronJobGone,
                JobsRules.CronJobGone
            );
        }

        var running = await _HasRunningOccurrenceAsync(cronJob, cancellationToken).ConfigureAwait(false);
        var inProgress = await _HasInProgressOccurrenceAsync(cronJob, cancellationToken).ConfigureAwait(false);

        return (
            JobsRules.RunNow(cronJob, running),
            JobsRules.Pause(cronJob),
            JobsRules.Resume(cronJob),
            JobsRules.EditCron(cronJob),
            JobsRules.DeleteCron(cronJob, inProgress)
        );
    }

    // Only a requeueable time job needs the chain read, which is the one extra lookup the rule set makes.
    private async Task<bool> _IsChainMemberAsync(JobRunSummary run, CancellationToken cancellationToken)
    {
        if (run.Kind != JobRunKind.TimeJob || !JobRequeueRules.IsRequeueableStatus(run.Status))
        {
            return false;
        }

        return run.WorkflowId is not null
            || run.ParentId is not null
            || (await _reader.GetChildIdsAsync(run.Id, cancellationToken).ConfigureAwait(false)).Count != 0;
    }

    private Task<JobWorkflowStatus?> _GetWorkflowStatusAsync(JobRunSummary run, CancellationToken cancellationToken)
    {
        return run.Kind == JobRunKind.TimeJob && run.WorkflowId is { } workflowId && run.ParentId is null
            ? _reader.GetWorkflowStatusAsync(workflowId, cancellationToken)
            : Task.FromResult<JobWorkflowStatus?>(null);
    }

    // The next scheduled occurrence waits Idle on every active cron job, so only a claimed or running one counts.
    private async Task<bool> _HasRunningOccurrenceAsync(CronJobEntity cronJob, CancellationToken cancellationToken)
    {
        if (!CronOverlapRule.ForbidsOverlap(cronJob.OnOverlap))
        {
            return false;
        }

        var running = await _reader
            .CountRunsAsync(
                new JobRunQuery
                {
                    Kind = JobRunKind.CronJobOccurrence,
                    CronJobId = cronJob.Id,
                    Statuses = [JobStatus.Queued, JobStatus.InProgress],
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        return running.Count > 0 || await _HasUnfinishedWorkflowAsync(cronJob, cancellationToken).ConfigureAwait(false);
    }

    private async Task<(DashboardRowResult Row, bool Refused)> _EditAsync(
        DashboardCommandRequest request,
        JobRunSummary run,
        string id,
        CancellationToken cancellationToken
    )
    {
        if (JobsRules.Edit(run) is { } refusal)
        {
            return (_Skipped(id, refusal), true);
        }

        if (!_TryReadEdit(request.Arguments, out var edit, out var invalid))
        {
            return (_Failed(id, invalid), true);
        }

        if (edit.ReplacesRequest && _RewritesForeignContract(run))
        {
            return (_Failed(id, JobsRules.UnsupportedContractEdit), true);
        }

        if (await _writer.EditTimeJobAsync(run.Id, edit, cancellationToken).ConfigureAwait(false) is { } error)
        {
            return (_Failed(id, error), true);
        }

        await _publisher
            .TryPublishAsync(JobChangeKind.TimeJob, run.Id, affectsAttention: false, cancellationToken)
            .ConfigureAwait(false);

        return (_Done(id), false);
    }

    private async Task<(DashboardRowResult Row, bool Refused)> _DuplicateAsync(
        DashboardCommandRequest request,
        JobRunSummary run,
        string id,
        CancellationToken cancellationToken
    )
    {
        var inChain = await _IsInChainAsync(run, cancellationToken).ConfigureAwait(false);

        if (_DuplicateRefusal(run, inChain) is { } refusal)
        {
            return (_Skipped(id, refusal), true);
        }

        Guid? created;

        try
        {
            created = await _writer
                .DuplicateTimeJobAsync(run.Id, _Instant(request.Arguments, ScheduledAtArgument), cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception exception)
            when (exception
                    is ArgumentException
                        or JobValidationException
                        or JobSchedulePolicyRejectedException
                        or JobSchedulePolicyNotFoundException
            )
        {
            return (_Failed(id, exception.Message), true);
        }

        if (created is not { } copy)
        {
            return (_Skipped(id, JobsRules.RunGone), true);
        }

        await _publisher
            .TryPublishAsync(JobChangeKind.TimeJob, copy, affectsAttention: false, cancellationToken)
            .ConfigureAwait(false);

        return (
            new DashboardRowResult
            {
                Id = id,
                Outcome = DashboardRowOutcome.Done,
                Created = new ObjectRef
                {
                    Module = _moduleId,
                    Kind = JobsViews.RunKind,
                    Id = copy.ToString(),
                },
            },
            false
        );
    }

    private async Task<(DashboardRowResult Row, bool Refused)> _ForceDeleteAsync(
        JobRunSummary run,
        string id,
        CancellationToken cancellationToken
    )
    {
        var inChain = await _IsInChainAsync(run, cancellationToken).ConfigureAwait(false);

        if (JobsRules.ForceDelete(run, inChain) is { } refusal)
        {
            return (_Skipped(id, refusal), true);
        }

        if (!await _writer.ForceDeleteTimeJobAsync(run.Id, cancellationToken).ConfigureAwait(false))
        {
            // The store refused because the run moved since it was read: answer with what it is now.
            var now = await _reader.GetRunAsync(run.Id, cancellationToken).ConfigureAwait(false);
            var reason = now is null
                ? JobsRules.RunGone
                : JobsRules.ForceDelete(now, isChainMember: now.WorkflowId is not null)
                    ?? "Changed while deleting — try again";

            return (_Skipped(id, reason), true);
        }

        _publisher.PublishRemoved(JobChangeKind.TimeJob, run.Id);

        return (_Done(id), false);
    }

    private async Task<(DashboardRowResult Row, bool Refused)> _DeleteCronJobAsync(
        CronJobEntity cronJob,
        string id,
        CancellationToken cancellationToken
    )
    {
        var inProgress = await _HasInProgressOccurrenceAsync(cronJob, cancellationToken).ConfigureAwait(false);

        if (JobsRules.DeleteCron(cronJob, inProgress) is { } refusal)
        {
            return (_Skipped(id, refusal), true);
        }

        if (await _writer.DeleteCronJobAsync(cronJob.Id, cancellationToken).ConfigureAwait(false) is not { } removed)
        {
            // The store refused because an occurrence started since the check, or the job went meanwhile.
            var reason = await _reader.GetCronJobAsync(cronJob.Id, cancellationToken).ConfigureAwait(false) is null
                ? JobsRules.CronJobGone
                : JobsRules.RunningCronDelete;

            return (_Skipped(id, reason), true);
        }

        _publisher.PublishCronJobRemoved(cronJob.Id);

        return (
            new DashboardRowResult
            {
                Id = id,
                Outcome = DashboardRowOutcome.Done,
                Reason =
                    removed == 1
                        ? "1 stored occurrence removed"
                        : removed.ToString(CultureInfo.InvariantCulture) + " stored occurrences removed",
            },
            false
        );
    }

    private async Task<string?> _SchedulePolicyRefusalAsync(string name, CancellationToken cancellationToken)
    {
        var policies = await _reader.GetSchedulePoliciesAsync(cancellationToken).ConfigureAwait(false);
        var policy = policies.FirstOrDefault(x => string.Equals(x.Policy.Name, name, StringComparison.Ordinal));

        return policy is null ? JobsRules.SchedulePolicyGone : JobsRules.DeleteSchedulePolicy(policy);
    }

    private async Task<(DashboardRowResult Row, bool Refused)> _DeleteSchedulePolicyAsync(
        string name,
        CancellationToken cancellationToken
    )
    {
        if (await _SchedulePolicyRefusalAsync(name, cancellationToken).ConfigureAwait(false) is { } refusal)
        {
            return (_Skipped(name, refusal), true);
        }

        try
        {
            return await _writer.DeleteSchedulePolicyAsync(name, cancellationToken).ConfigureAwait(false)
                ? (_Done(name), false)
                : (_Skipped(name, JobsRules.SchedulePolicyGone), true);
        }
        catch (JobSchedulePolicyInUseException exception)
        {
            // Something started referencing it between the check and the store's own check.
            return (_Skipped(name, exception.Message), true);
        }
    }

    // Unlike the requeue read, membership here does not depend on the run's status: a finished or running step is
    // still part of its chain.
    private async Task<bool> _IsInChainAsync(JobRunSummary run, CancellationToken cancellationToken)
    {
        if (run.Kind != JobRunKind.TimeJob)
        {
            return false;
        }

        return run.WorkflowId is not null
            || run.ParentId is not null
            || (await _reader.GetChildIdsAsync(run.Id, cancellationToken).ConfigureAwait(false)).Count != 0;
    }

    // Unlike the overlap read, only a started occurrence holds a delete: a claimed one has not run any code yet.
    private async Task<bool> _HasInProgressOccurrenceAsync(CronJobEntity cronJob, CancellationToken cancellationToken)
    {
        var running = await _reader
            .CountRunsAsync(
                new JobRunQuery
                {
                    Kind = JobRunKind.CronJobOccurrence,
                    CronJobId = cronJob.Id,
                    Statuses = [JobStatus.InProgress],
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        return running.Count > 0 || await _HasUnfinishedWorkflowAsync(cronJob, cancellationToken).ConfigureAwait(false);
    }

    // The workflow's steps are time jobs, so no occurrence status says the last firing is still going.
    private async Task<bool> _HasUnfinishedWorkflowAsync(CronJobEntity cronJob, CancellationToken cancellationToken)
    {
        return cronJob.WorkflowTemplate is not null
            && await _reader.HasUnfinishedRecurringWorkflowAsync(cronJob.Id, cancellationToken).ConfigureAwait(false);
    }

    // A copy runs on this host, so a function it no longer registers, or a request stored under another contract,
    // has nothing to run it.
    private string? _DuplicateRefusal(JobRunSummary run, bool inChain)
    {
        if (JobsRules.Duplicate(run, inChain) is { } refusal)
        {
            return refusal;
        }

        var function = _reader.Functions.FirstOrDefault(candidate =>
            string.Equals(candidate.Name, run.Function, StringComparison.Ordinal)
        );

        if (function is null)
        {
            return JobsRules.FunctionNotRegistered;
        }

        return
            run.ContractVersion is { } version
            && !string.Equals(version, function.ContractVersion, StringComparison.Ordinal)
            ? JobsRules.UnsupportedContractDuplicate
            : null;
    }

    // The request shown was bound to the stored contract; rewriting it under today's type could drop fields. A row
    // with no stored version predates versioning, so it differs from any registered one.
    private bool _RewritesForeignContract(JobRunSummary run)
    {
        var function = _reader.Functions.FirstOrDefault(candidate =>
            string.Equals(candidate.Name, run.Function, StringComparison.Ordinal)
        );

        return function is not null
            && !string.Equals(run.ContractVersion, function.ContractVersion, StringComparison.Ordinal);
    }

    private static bool _TryReadEdit(
        IReadOnlyDictionary<string, JsonElement> arguments,
        out JobsDashboardTimeJobEdit edit,
        out string invalid
    )
    {
        invalid = string.Empty;
        TimeSpan[]? delays = null;

        if (_Text(arguments, RetryDelaysArgument) is { } text && !_TryReadDelays(text, out delays))
        {
            edit = new JobsDashboardTimeJobEdit();
            invalid = "Retry delays must be a JSON array of seconds, such as [0.5, 30, 300]";

            return false;
        }

        var request = _Text(arguments, RequestArgument);

        edit = new JobsDashboardTimeJobEdit
        {
            ScheduledAt = _Instant(arguments, ScheduledAtArgument),
            ReplacesRequest = request is not null,
            RequestJson = request,
            // The shell's whole-number check accepts 5.0 and bounds the value, but GetInt32 refuses any token with a
            // fraction part, so the value is read as a decimal.
            Retries =
                arguments.TryGetValue(RetriesArgument, out var retries)
                && retries.ValueKind == JsonValueKind.Number
                && retries.TryGetDecimal(out var count)
                    ? (int)count
                    : null,
            RetryDelays = delays,
        };

        return true;
    }

    // The shell checked the text is JSON, not that it is a list of delays in seconds.
    private static bool _TryReadDelays(string text, out TimeSpan[]? delays)
    {
        delays = null;

        try
        {
            using var document = JsonDocument.Parse(text);

            if (document.RootElement.ValueKind != JsonValueKind.Array)
            {
                return false;
            }

            var values = new List<TimeSpan>(document.RootElement.GetArrayLength());

            foreach (var item in document.RootElement.EnumerateArray())
            {
                if (
                    item.ValueKind != JsonValueKind.Number
                    || !item.TryGetDouble(out var seconds)
                    || seconds is < 0 or > JobsRequestRules.MaxRetryDelaySeconds
                )
                {
                    return false;
                }

                values.Add(TimeSpan.FromSeconds(seconds));
            }

            delays = [.. values];

            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    // The shell accepted only ISO 8601 text with an offset, so the instant is unambiguous.
    private static DateTimeOffset? _Instant(IReadOnlyDictionary<string, JsonElement> arguments, string name)
    {
        return arguments.TryGetValue(name, out var value) && value.TryGetDateTimeOffset(out var instant)
            ? instant.ToUniversalTime()
            : null;
    }

    private JobOperationKind _OperationKind(string commandId)
    {
        return OperationKinds.TryGetValue(commandId, out var kind)
            ? kind
            : throw new ArgumentException($"Command '{commandId}' does not run over a filter.", nameof(commandId));
    }

    private IReadOnlyDictionary<string, JobOperationKind> OperationKinds =>
        field ??= new Dictionary<string, JobOperationKind>(StringComparer.Ordinal)
        {
            [RequeueId] = JobOperationKind.Requeue,
            [CancelId] = JobOperationKind.Cancel,
            [DeleteId] = JobOperationKind.Delete,
        };

    /// <summary>
    /// The filter the operator log records: the parsed filter with its correlation id replaced by a marker, because the
    /// log keeps the scope as long as the host keeps logs and an id can name a customer's order or request.
    /// <see langword="null"/> when the filter has no correlation id, so the log records the filter as sent.
    /// </summary>
    private static JsonElement? _LoggedFilter(JobsRunScope filter)
    {
        return string.IsNullOrEmpty(filter.CorrelationId)
            ? null
            : JsonSerializer.SerializeToElement(
                filter with
                {
                    CorrelationId = RedactedCorrelationId,
                },
                JobsDashboardJsonContext.Default.JobsRunScope
            );
    }

    private static JobsRunScope _ParseFilter(JsonElement filter)
    {
        JobsRunScope scope;

        try
        {
            scope = filter.Deserialize(JobsDashboardJsonContext.Default.JobsRunScope) ?? new JobsRunScope();
        }
        catch (JsonException exception)
        {
            throw new ArgumentException("The filter is not a Jobs run filter.", nameof(filter), exception);
        }

        CommandRules.ThrowOnUnknownFilterFields(scope.UnknownFields);

        if (scope.Kind is { } kind && !Enum.IsDefined(kind))
        {
            throw new ArgumentException("The filter names an unknown run kind.", nameof(filter));
        }

        if (scope.Statuses is { } statuses)
        {
            foreach (var status in statuses)
            {
                if (!Enum.IsDefined(status))
                {
                    throw new ArgumentException("The filter names an unknown run status.", nameof(filter));
                }
            }
        }

        return scope;
    }

    // The mark carries both freezes: Requeue and Delete stop at the marker, Cancel at the confirm time.
    private static string _FormatMark(JobOperationScope scope)
    {
        return scope.HighWaterMark.UtcTicks.ToString(CultureInfo.InvariantCulture)
            + _MarkSeparator
            + scope.ConfirmedAt.UtcTicks.ToString(CultureInfo.InvariantCulture);
    }

    private static (DateTimeOffset HighWater, DateTimeOffset ConfirmedAt) _ParseMark(string mark)
    {
        var parts = mark.Split(_MarkSeparator);

        if (
            parts.Length == 2
            && long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var highWater)
            && long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var confirmedAt)
            && highWater <= DateTimeOffset.MaxValue.UtcTicks
            && confirmedAt <= DateTimeOffset.MaxValue.UtcTicks
        )
        {
            return (new DateTimeOffset(highWater, TimeSpan.Zero), new DateTimeOffset(confirmedAt, TimeSpan.Zero));
        }

        throw new ArgumentException($"'{mark}' is not a Jobs Operation mark.", nameof(mark));
    }

    private static string _RequeueReason(JobRequeueOutcome outcome) =>
        outcome switch
        {
            JobRequeueOutcome.NotFound => JobsRules.RunGone,
            JobRequeueOutcome.ChainMember => JobsRules.ChainMember,
            JobRequeueOutcome.SupersededGeneration => JobsRules.SupersededGeneration,
            JobRequeueOutcome.Overlap => JobsRules.OverlapForbidden,
            JobRequeueOutcome.RecurringWorkflow => JobsRules.RecurringWorkflowRequeue,
            JobRequeueOutcome.Conflict => "Changed since it was read — not requeued again",
            _ => JobsRules.NotRequeueable,
        };

    private static JobChangeKind _ChangeKind(JobRunKind kind) =>
        kind == JobRunKind.TimeJob ? JobChangeKind.TimeJob : JobChangeKind.CronJobOccurrence;

    private static string? _Text(IReadOnlyDictionary<string, JsonElement> arguments, string name) =>
        arguments.TryGetValue(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    // The shell's whole-number check accepts tokens with a zero fractional part such as 1.0,
    // while TryGetInt64 rejects any token with a decimal point, so read through decimal.
    private static long? _WholeLong(IReadOnlyDictionary<string, JsonElement> arguments, string name) =>
        arguments.TryGetValue(name, out var value)
        && value.ValueKind == JsonValueKind.Number
        && value.TryGetDecimal(out var whole)
        && decimal.Truncate(whole) == whole
        && whole is >= long.MinValue and <= long.MaxValue
            ? (long)whole
            : null;

    private async Task<(string? Resume, string? Skip, string? Resolve, string? Retry)> _WorkflowRefusalsAsync(
        string id,
        CancellationToken cancellationToken
    )
    {
        var workflow = Guid.TryParse(id, out var guid)
            ? await _reader.GetWorkflowAsync(guid, cancellationToken).ConfigureAwait(false)
            : null;

        if (workflow is null)
        {
            const string gone = "Workflow no longer exists.";
            return (gone, gone, gone, gone);
        }

        var retry =
            workflow.AvailableActions.HasFlag(JobWorkflowActions.Retry) ? null
            : workflow.Status != JobWorkflowStatus.Failed
                ? $"Workflow is {workflow.Status}; retry is only available when Failed."
            : workflow.EndReason == JobWorkflowEndReason.Deadline
                ? "Workflow ended because its deadline elapsed and cannot be retried."
            : "Workflow is not eligible for forward retry, for example while another run of its recurring "
                + "definition is unfinished.";

        if (workflow.Status != JobWorkflowStatus.CompensationFailed)
        {
            var reason = $"Workflow is {workflow.Status}; repair is only available in CompensationFailed.";
            return (reason, reason, reason, retry);
        }

        var resume = workflow.AvailableActions.HasFlag(JobWorkflowActions.ResumeCompensation)
            ? null
            : "No failed compensations are available to resume.";
        var skip = workflow.AvailableActions.HasFlag(JobWorkflowActions.SkipCompensation)
            ? null
            : "No failed compensations are available to skip.";
        var resolve = workflow.AvailableActions.HasFlag(JobWorkflowActions.Resolve)
            ? null
            : "Workflow cannot be resolved while rollback attempts are still active.";
        return (resume, skip, resolve, retry);
    }

    private Task<(DashboardRowResult Row, bool Refused)> _ApplySkipCompensationAsync(
        DashboardCommandRequest request,
        string id,
        CancellationToken cancellationToken
    )
    {
        var rawUndoId = _Text(request.Arguments, CompensationJobIdArgument);
        if (!Guid.TryParse(rawUndoId, out var undoId))
        {
            return Task.FromResult((_Skipped(id, "Compensation job ID must be a valid GUID."), true));
        }

        return _ApplyWorkflowRepairAsync(
            request,
            id,
            (wfId, repair, ct) => _writer.SkipWorkflowCompensationAsync(wfId, undoId, repair, ct),
            cancellationToken
        );
    }

    private async Task<(DashboardRowResult Row, bool Refused)> _ApplyWorkflowRepairAsync(
        DashboardCommandRequest request,
        string id,
        Func<Guid, JobWorkflowRepair, CancellationToken, Task<bool>> execute,
        CancellationToken cancellationToken,
        string refusal = "Workflow state or revision changed before your repair was applied."
    )
    {
        if (!Guid.TryParse(id, out var workflowId))
        {
            return (_Skipped(id, "Workflow no longer exists."), true);
        }

        if (
            _WholeLong(request.Arguments, ExpectedRevisionArgument) is not { } expectedRevision
            || expectedRevision <= 0
        )
        {
            return (_Skipped(id, "Expected revision must be a positive integer."), true);
        }

        var trimmedReason = request.Reason?.Trim() ?? string.Empty;
        if (trimmedReason.Length is 0 or > JobWorkflowRepair.ReasonMaxLength)
        {
            return (
                _Skipped(id, $"Reason is required and must be at most {JobWorkflowRepair.ReasonMaxLength} characters."),
                true
            );
        }

        if (!_TryResolveSignedInActor(request.User, out var actor, out var actorError))
        {
            return (_Skipped(id, actorError!), true);
        }

        JobWorkflowRepair repair;
        try
        {
            repair = new JobWorkflowRepair
            {
                ExpectedRevision = expectedRevision,
                Actor = actor,
                Reason = trimmedReason,
            };
            repair.Validate();
        }
        catch (ArgumentException ex)
        {
            return (_Skipped(id, ex.Message), true);
        }

        var existing = await _reader.GetWorkflowAsync(workflowId, cancellationToken).ConfigureAwait(false);
        if (existing is null)
        {
            return (_Skipped(id, "Workflow no longer exists."), true);
        }

        var accepted = await execute(workflowId, repair, cancellationToken).ConfigureAwait(false);
        if (!accepted)
        {
            return (_Skipped(id, refusal), true);
        }

        // The repair has already committed. A readback or publication failure must never turn a committed repair
        // into an error response; TryPublishAsync logs the failure and the change reader catches up.
        await _publisher
            .TryPublishAsync(JobChangeKind.Workflow, workflowId, affectsAttention: true, cancellationToken)
            .ConfigureAwait(false);

        return (_Done(id), false);
    }

    private static bool _TryResolveSignedInActor(
        System.Security.Claims.ClaimsPrincipal? user,
        out string actor,
        out string? refusal
    )
    {
        actor = string.Empty;
        refusal = null;

        if (user?.Identity is not { IsAuthenticated: true } identity)
        {
            refusal = "Workflow repair requires an authenticated operator identity.";
            return false;
        }

        static bool IsPlaceholder(string? value) =>
            string.IsNullOrWhiteSpace(value)
            || string.Equals(value.Trim(), "anonymous", StringComparison.OrdinalIgnoreCase)
            || string.Equals(value.Trim(), "host-user", StringComparison.OrdinalIgnoreCase);

        // Prefer the display name unless it collides with a host placeholder, in which case fall back to a verified
        // NameIdentifier or sub claim before refusing unidentified principals.
        string? candidate = !IsPlaceholder(identity.Name)
            ? identity.Name
            : user.FindFirst(c =>
                string.Equals(c.Type, System.Security.Claims.ClaimTypes.NameIdentifier, StringComparison.Ordinal)
                && !IsPlaceholder(c.Value)
            )?.Value
                ?? user.FindFirst(c =>
                    string.Equals(c.Type, "sub", StringComparison.Ordinal) && !IsPlaceholder(c.Value)
                )?.Value;

        if (IsPlaceholder(candidate))
        {
            refusal = "Workflow repair cannot run under an unidentified or placeholder principal.";
            return false;
        }

        var trimmed = candidate!.Trim();
        if (trimmed.Length > JobWorkflowRepair.ActorMaxLength)
        {
            refusal = $"Signed-in operator identity exceeds {JobWorkflowRepair.ActorMaxLength} characters.";
            return false;
        }

        actor = trimmed;
        return true;
    }

    private static DashboardRowResult _Done(string id) => new() { Id = id, Outcome = DashboardRowOutcome.Done };

    private async Task<(string? Stop, string? Start)> _NodeRefusalsAsync(
        string nodeIdentity,
        System.Security.Claims.ClaimsPrincipal? user,
        CancellationToken cancellationToken
    )
    {
        var nodes = await _reader.GetNodesAsync(cancellationToken).ConfigureAwait(false);
        var node = nodes.FirstOrDefault(n => string.Equals(n.Identity, nodeIdentity, StringComparison.Ordinal));

        if (node is null)
        {
            return ("Node is not live.", "Node is not live.");
        }

        if (node.IsLocal)
        {
            if (!JobsForwarding.RunsScheduler(_scheduler))
            {
                return (JobsForwarding.SchedulerNotHostedReason, JobsForwarding.SchedulerNotHostedReason);
            }

            return _scheduler.IsRunning
                ? (null, "Scheduler is already running.")
                : ("Scheduler is already stopped.", null);
        }

        if (_forwarding is null)
        {
            return (JobsForwarding.ForwardingDisabledReason, JobsForwarding.ForwardingDisabledReason);
        }

        var local = nodes.FirstOrDefault(static n => n.IsLocal);
        var localNodeId = local is not null ? JobsForwarding.NodeIdOf(local.Identity) : string.Empty;
        var (state, reason) = await _forwarding
            .GetPeerSchedulerStateAsync(node.Identity, localNodeId, user, cancellationToken)
            .ConfigureAwait(false);

        return state switch
        {
            JobsForwarding.RunningState => (null, "Scheduler is already running."),
            JobsForwarding.StoppedState => ("Scheduler is already stopped.", null),
            _ => (reason ?? "Scheduler state is unknown.", reason ?? "Scheduler state is unknown."),
        };
    }

    private async Task<(DashboardRowResult Row, bool Refused)> _ControlSchedulerAsync(
        DashboardCommandRequest request,
        string id,
        bool stop,
        CancellationToken cancellationToken
    )
    {
        if (JobsForwarding.IsForwarded(request.User))
        {
            return await _ApplyLocalSchedulerAsync(id, stop, cancellationToken).ConfigureAwait(false);
        }

        var nodes = await _reader.GetNodesAsync(cancellationToken).ConfigureAwait(false);
        var target = nodes.FirstOrDefault(n => string.Equals(n.Identity, id, StringComparison.Ordinal));

        if (target is null)
        {
            return (_Skipped(id, "Node is not live."), true);
        }

        if (target.IsLocal)
        {
            return await _ApplyLocalSchedulerAsync(id, stop, cancellationToken).ConfigureAwait(false);
        }

        if (_forwarding is null)
        {
            return (_Failed(id, JobsForwarding.ForwardingDisabledReason), true);
        }

        var local = nodes.FirstOrDefault(static n => n.IsLocal);
        var localNodeId = local is not null ? JobsForwarding.NodeIdOf(local.Identity) : string.Empty;

        return await _forwarding
            .ExecuteOnPeerAsync(target.Identity, localNodeId, request, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<(DashboardRowResult Row, bool Refused)> _ApplyLocalSchedulerAsync(
        string id,
        bool stop,
        CancellationToken cancellationToken
    )
    {
        if (!JobsForwarding.RunsScheduler(_scheduler))
        {
            return (_Skipped(id, JobsForwarding.SchedulerNotHostedReason), true);
        }

        if (stop)
        {
            if (!_scheduler.IsRunning)
            {
                return (_Skipped(id, "Scheduler is already stopped."), true);
            }

            await _scheduler.StopAsync(cancellationToken).ConfigureAwait(false);

            return (_Done(id), false);
        }

        if (_scheduler.IsRunning)
        {
            return (_Skipped(id, "Scheduler is already running."), true);
        }

        await _scheduler.StartAsync(cancellationToken).ConfigureAwait(false);

        return (_Done(id), false);
    }

    private static DashboardRowResult _Skipped(string id, string reason) =>
        new()
        {
            Id = id,
            Outcome = DashboardRowOutcome.Skipped,
            Reason = reason,
        };

    // A storage failure's message reaches the operator's browser, so it is masked like a log entry's.
    private DashboardRowResult _Failure(string id, Exception exception)
    {
        logger?.LogJobsCommandFailed(exception, id);

        return _Failed(id, textMasker?.Mask(exception.Message) ?? exception.Message);
    }

    private static DashboardRowResult _Failed(string id, string reason) =>
        new()
        {
            Id = id,
            Outcome = DashboardRowOutcome.Failed,
            Reason = reason,
        };

    private static DashboardCommandAvailability _Answer(ObjectRef target, string commandId, string? refusal) =>
        new()
        {
            Target = target,
            CommandId = commandId,
            Allowed = refusal is null,
            DisabledReason = refusal,
        };

    private readonly record struct RunRefusals(
        string? Requeue,
        string? Cancel,
        string? Delete,
        string? Edit,
        string? Duplicate,
        string? ForceDelete
    );
}

internal static partial class JobsCommandsLogs
{
    [LoggerMessage(
        EventId = 2040,
        EventName = "JobsDashboardCommandFailed",
        Level = LogLevel.Warning,
        Message = "Jobs dashboard command failed on {RowId}; the row is reported failed."
    )]
    internal static partial void LogJobsCommandFailed(this ILogger logger, Exception exception, string rowId);
}
