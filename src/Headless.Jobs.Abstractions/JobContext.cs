// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics.CodeAnalysis;
using Headless.Checks;
using Headless.Jobs.Internal;
using Microsoft.Extensions.DependencyInjection;

namespace Headless.Jobs;

/// <summary>
/// Typed job execution context that carries a strongly-typed deserialized request payload alongside the
/// base scheduling metadata.
/// </summary>
/// <typeparam name="TArgs">The deserialized argument type stored in the job row.</typeparam>
/// <remarks>
/// Initializes a typed context by copying every base member from <paramref name="jobContext"/>
/// through the base copy constructor — so a member added to <see cref="JobContext"/> is never
/// silently dropped here — and attaching the deserialized <paramref name="request"/>.
/// </remarks>
/// <param name="jobContext">The base context supplied by the scheduler.</param>
/// <param name="request">The deserialized request payload for this execution.</param>
[PublicAPI]
[method: SetsRequiredMembers]
public class JobContext<TArgs>(JobContext jobContext, TArgs request) : JobContext(jobContext)
{
    /// <summary>The deserialized request payload for this job execution.</summary>
    public TArgs Request { get; set; } = request;
}

/// <summary>
/// Runtime context passed to a job by the scheduler. Exposes scheduling metadata and
/// provides hooks for cooperative cancellation and cron-skip control.
/// </summary>
[PublicAPI]
public class JobContext
{
    /// <summary>Initializes a new context; the scheduler populates its members via an object initializer.</summary>
    public JobContext() { }

    /// <summary>
    /// Copy constructor used by the typed <see cref="JobContext{TArgs}"/> to clone an existing
    /// context. Every base member is copied here in one place, so a member added to this base is never silently
    /// dropped when a typed context wraps a base one.
    /// </summary>
    /// <param name="other">The context to copy from.</param>
    [SetsRequiredMembers]
    protected JobContext(JobContext other)
    {
        ServiceScope = other.ServiceScope;
        Id = other.Id;
        Type = other.Type;
        RetryCount = other.RetryCount;
        IsDue = other.IsDue;
        ScheduledFor = other.ScheduledFor;
        RecoveredFromUtc = other.RecoveredFromUtc;
        Lateness = other.Lateness;
        FunctionName = other.FunctionName;
        ContractVersion = other.ContractVersion;
        CorrelationId = other.CorrelationId;
        CausationId = other.CausationId;
        TenantId = other.TenantId;
        Culture = other.Culture;
        UICulture = other.UICulture;
        ProgressSink = other.ProgressSink;
        JoinPolicy = other.JoinPolicy;
        WorkflowId = other.WorkflowId;
        StepName = other.StepName;
        ResultName = other.ResultName;
        ResultVersion = other.ResultVersion;
        DecisionPath = other.DecisionPath;
        CompensationForStepId = other.CompensationForStepId;
        AttemptState = other.AttemptState;
    }

    internal AsyncServiceScope ServiceScope { get; set; }

    internal IJobProgressSink? ProgressSink { get; set; }

    internal JobAttemptState? AttemptState { get; set; }

    /// <summary>
    /// Identifier of the workflow instance this step belongs to, or <see langword="null"/> for standalone jobs and cron
    /// occurrences.
    /// </summary>
    public Guid? WorkflowId { get; internal set; }

    /// <summary>
    /// Optional display label assigned to this workflow step (or defaulted from its bound output key), or
    /// <see langword="null"/> when unlabeled.
    /// </summary>
    public string? StepName { get; internal set; }

    /// <summary>Bound output key name for this workflow step, or <see langword="null"/> when unbound.</summary>
    public string? ResultName { get; internal set; }

    /// <summary>Bound output key schema version for this workflow step, or <see langword="null"/> when unbound.</summary>
    public string? ResultVersion { get; internal set; }

    /// <summary>
    /// Declared decision path name when this workflow step is the root of a decision path, or <see langword="null"/>
    /// otherwise.
    /// </summary>
    public string? DecisionPath { get; internal set; }

    /// <summary>
    /// Identifier of the forward workflow step this job compensates when executing a rollback undo job, or
    /// <see langword="null"/> for forward steps and ordinary jobs.
    /// </summary>
    public Guid? CompensationForStepId { get; internal set; }

    /// <summary><see langword="true"/> when this execution is a workflow compensation undo job.</summary>
    public bool IsCompensationJob => CompensationForStepId is not null;

    /// <summary>Payload schema version selected before deserialization.</summary>
    public string ContractVersion { get; internal set; } = JobContract.InitialVersion;

    /// <summary>Root business correlation, independent of trace and attempt identities.</summary>
    public string? CorrelationId { get; internal set; }

    /// <summary>Immediate business cause of this execution.</summary>
    public string? CausationId { get; internal set; }

    /// <summary>Persisted tenant restored around this execution; null denotes system scope.</summary>
    public string? TenantId { get; internal set; }

    /// <summary>Persisted formatting culture tag restored around this execution, or <see langword="null"/> when none was recorded.</summary>
    public string? Culture { get; internal set; }

    /// <summary>Persisted UI culture tag restored around this execution, or <see langword="null"/> when none was recorded.</summary>
    public string? UICulture { get; internal set; }

    /// <summary>Unique identifier of the job row (time job or cron occurrence) being executed.</summary>
    public Guid Id { get; internal set; }

    /// <summary>
    /// The join policy when this run is the join step of a fan-out, or <see langword="null"/> for any other run.
    /// </summary>
    public JoinPolicy? JoinPolicy { get; internal set; }

    /// <summary>Whether the execution is a time job or a cron occurrence.</summary>
    public JobType Type { get; internal set; }

    /// <summary>Number of times this job has been retried before the current attempt.</summary>
    public int RetryCount { get; internal set; }

    /// <summary>
    /// <see langword="true"/> when the job's execution time was in the past at dispatch time
    /// (i.e., the job was picked up from the stale-job backlog rather than dispatched live).
    /// </summary>
    public bool IsDue { get; internal set; }

    /// <summary>
    /// The time this job was scheduled to run (UTC). For time jobs this equals the row's
    /// <c>ExecutionTime</c>; for cron occurrences it equals the occurrence's <c>ExecutionTime</c>.
    /// </summary>
    public DateTime ScheduledFor { get; internal set; }

    /// <summary>
    /// For a run materialized by misfire recovery, the first unaccounted-for missed instant it stands in for;
    /// <see langword="null"/> for a normally dispatched run.
    /// </summary>
    /// <remarks>
    /// Read from the occurrence rather than derived at execution time, because by then the definition's watermark has
    /// already advanced past the backlog — a run reclaimed after a restart could not otherwise reconstruct what it
    /// stands for.
    /// <para>
    /// A coalesced run represents every unresolved occurrence missed during the outage, not just this instant. Job
    /// code doing incremental work should treat this as the lower bound of the window to process; the value is exact
    /// even when the missed count was too large to enumerate, because it is the first unresolved occurrence after the
    /// watermark.
    /// </para>
    /// </remarks>
    public DateTime? RecoveredFromUtc { get; internal set; }

    /// <summary>Whether this run was materialized by misfire recovery rather than dispatched normally.</summary>
    public bool IsRecoveryRun => RecoveredFromUtc is not null;

    /// <summary>
    /// How late this run started relative to <see cref="ScheduledFor"/>. Near zero for a normally dispatched run;
    /// for a recovery run it measures from the first unaccounted-for missed instant, so it spans the unresolved part
    /// of the outage.
    /// </summary>
    /// <remarks>
    /// Never negative: a run observed to start fractionally before its scheduled instant — possible when the store's
    /// clock and this node's differ by a few milliseconds — reports <see cref="TimeSpan.Zero"/> rather than a negative
    /// lateness that no consumer expects.
    /// </remarks>
    public TimeSpan Lateness { get; internal set; }

    /// <summary>The registered function name that identifies this job handler.</summary>
    public required string FunctionName { get; init; }

    /// <summary>
    /// Durably requests cooperative cancellation of this time job. The current owner observes the persisted request;
    /// this method does not directly signal process-local execution state.
    /// </summary>
    /// <param name="cancellationToken">Cancels only the durable request operation.</param>
    /// <returns><see langword="true"/> only when a new durable request was recorded.</returns>
    /// <exception cref="InvalidOperationException">This context represents a cron occurrence.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> is cancelled.</exception>
    public Task<bool> RequestCancellationAsync(CancellationToken cancellationToken = default)
    {
        if (Type != JobType.TimeJob)
        {
            throw new InvalidOperationException("Durable cancellation is supported only for time jobs.");
        }

        return ServiceScope.ServiceProvider.GetRequiredService<IJobScheduler>().CancelAsync(Id, cancellationToken);
    }

    /// <summary>
    /// Reads the outcome of every branch of the fan-out this run joins. Every branch has reached a terminal state by
    /// the time the join runs, so each <see cref="JobJoinBranch.Status"/> is final.
    /// </summary>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The branches, ordered by their identifier.</returns>
    /// <exception cref="InvalidOperationException">This run is not the join step of a fan-out.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> is cancelled.</exception>
    public async Task<IReadOnlyList<JobJoinBranch>> GetJoinBranchesAsync(CancellationToken cancellationToken = default)
    {
        if (JoinPolicy is null)
        {
            throw new InvalidOperationException("Only the join step of a fan-out has branches to read.");
        }

        return await ServiceScope
            .ServiceProvider.GetRequiredService<IInternalJobManager>()
            .GetJoinBranchesAsync(Id, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Records how far this run has got. The scheduler persists the latest report on the time job or cron occurrence
    /// row, where the dashboard reads it, but does not write on every call: the first report is written at once, then at
    /// most one write per <c>SchedulerOptionsBuilder.ProgressReportInterval</c> carries the latest value, and a report
    /// still unwritten when the run ends is written with its final status.
    /// </summary>
    /// <param name="percent">Completion from <c>0</c> to <c>100</c>, inclusive.</param>
    /// <param name="message">
    /// Optional human-readable status, at most <see cref="JobProgress.MessageMaxLength"/> characters. Each report
    /// replaces the previous one whole, so omitting the message clears the stored one.
    /// </param>
    /// <remarks>
    /// The call only records the value and never waits for the store, so it is cheap to call in a tight loop. A failed
    /// progress write is logged and never fails the run. Stored progress survives in-process retries and
    /// crash-recovery re-runs until the next report overwrites it. On a context the scheduler did not create, such as
    /// one built in a unit test, the call validates its arguments and records nothing.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="percent"/> is outside <c>0</c>–<c>100</c> or is not a finite number, or
    /// <paramref name="message"/> is longer than <see cref="JobProgress.MessageMaxLength"/>.
    /// </exception>
    public void ReportProgress(double percent, string? message = null)
    {
        var progress = new JobProgress(percent, message);
        ProgressSink?.Report(progress);
    }

    /// <summary>
    /// Records the durable output for this workflow step in the current attempt buffer. The value is serialized once
    /// here and persisted atomically only if this attempt reaches a fresh fenced <see cref="JobStatus.Succeeded"/> or
    /// <see cref="JobStatus.DueDone"/> transition; any other exit (including scope-disposal failure) discards it.
    /// </summary>
    /// <typeparam name="T">The output type declared by <paramref name="key"/>.</typeparam>
    /// <param name="key">The step output key bound to this workflow node or its typed fan-out.</param>
    /// <param name="value">
    /// The output value to persist. A <see langword="null"/> value is stored as JSON <see langword="null"/> and reads back as
    /// <see cref="JobValueAvailability.Available"/>, distinct from a missing value.
    /// </param>
    /// <exception cref="ArgumentNullException"><paramref name="key"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException">
    /// Called outside a forward workflow step, on an unbound step, with a mismatched key, more than once per attempt,
    /// with a payload exceeding the configured max value bytes, or on a stale attempt context. Invalid-output calls
    /// record a fatal non-retryable verdict on the attempt.
    /// </exception>
    public void SetResult<T>(JobStepKey<T> key, T value)
    {
        Argument.IsNotNull(key);

        if (AttemptState is null)
        {
            throw new InvalidOperationException("Step results can only be set inside a forward workflow step.");
        }

        AttemptState.SetResult(key, value);
    }

    /// <summary>
    /// Records the chosen <see cref="JobDecisionPath"/> for this decider step in the current attempt buffer. The
    /// choice is persisted atomically only if this attempt reaches a fresh fenced <see cref="JobStatus.Succeeded"/> or
    /// <see cref="JobStatus.DueDone"/> transition; any other exit discards it.
    /// </summary>
    /// <param name="path">One of the decision paths declared on this decider node.</param>
    /// <exception cref="ArgumentNullException"><paramref name="path"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException">
    /// Called outside a forward workflow step, on a non-decider node, with an undeclared path, with a path conflicting
    /// with an earlier choice in this attempt, or on a stale attempt context. Invalid decision calls record a fatal
    /// non-retryable verdict on the attempt.
    /// </exception>
    public void Decide(JobDecisionPath path)
    {
        Argument.IsNotNull(path);

        if (AttemptState is null)
        {
            throw new InvalidOperationException(
                "Decisions can only be recorded inside a forward workflow decider step."
            );
        }

        AttemptState.Decide(path);
    }

    /// <summary>
    /// Reads the durable output of a predecessor workflow step identified by <paramref name="key"/> (or this branch's
    /// own row when executing inside a branch of a typed <c>FanOut(key, ...)</c>).
    /// </summary>
    /// <typeparam name="T">The expected step output type.</typeparam>
    /// <param name="key">The step output key to read.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>
    /// A <see cref="JobStepResult{T}"/> with <see cref="JobValueAvailability.Available"/>,
    /// <see cref="JobValueAvailability.Incompatible"/> (without deserializing), or
    /// <see cref="JobValueAvailability.Missing"/>. Unknown or unauthorized names return
    /// <see cref="JobValueAvailability.Missing"/> with a <see langword="null"/> <see cref="JobStepResult{T}.Status"/>.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="key"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException">Called outside a workflow step context or on a stale attempt context.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> is cancelled.</exception>
    public Task<JobStepResult<T>> GetStepResultAsync<T>(
        JobStepKey<T> key,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(key);
        AttemptState?.EnsureActive();

        if (WorkflowId is not { } workflowId || Type != JobType.TimeJob)
        {
            throw new InvalidOperationException("Workflow step results can only be read inside a workflow step.");
        }

        return ServiceScope
            .ServiceProvider.GetRequiredService<IInternalJobManager>()
            .ReadStepResultAsync(workflowId, Id, TenantId, key, cancellationToken);
    }

    /// <summary>
    /// Reads the typed signal payload consumed by the ancestor workflow wait declared with <paramref name="key"/>.
    /// </summary>
    /// <typeparam name="T">The expected non-null signal payload type.</typeparam>
    /// <param name="key">The signal key declared on an ancestor wait node.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>
    /// A <see cref="JobValue{T}"/> indicating whether the signal payload is <see cref="JobValueAvailability.Available"/>,
    /// <see cref="JobValueAvailability.Incompatible"/> (without deserializing), or
    /// <see cref="JobValueAvailability.Missing"/> (for example on a <c>Catch</c> path after a wait timeout, or when no
    /// ancestor wait matches <paramref name="key"/>).
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="key"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException">Called outside a workflow step context or on a stale attempt context.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> is cancelled.</exception>
    public Task<JobValue<T>> GetSignalAsync<T>(JobSignalKey<T> key, CancellationToken cancellationToken = default)
        where T : notnull
    {
        Argument.IsNotNull(key);
        AttemptState?.EnsureActive();

        if (WorkflowId is not { } workflowId || Type != JobType.TimeJob)
        {
            throw new InvalidOperationException("Workflow wait signals can only be read inside a workflow step.");
        }

        return ServiceScope
            .ServiceProvider.GetRequiredService<IInternalJobManager>()
            .ReadSignalAsync(workflowId, Id, TenantId, key, cancellationToken);
    }

    /// <summary>
    /// Reads every branch's status and optional typed output for the typed fan-out group identified by
    /// <paramref name="key"/> in one bounded read, ordered by branch identifier.
    /// </summary>
    /// <typeparam name="T">The expected branch output type.</typeparam>
    /// <param name="key">The fan-out output key bound via <see cref="JobWorkflowNodeBuilder.FanOut{T}"/>.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>
    /// The branch results ordered by branch identifier when called from the join or its descendants; empty when
    /// <paramref name="key"/> is unknown, refers to a scalar step, or the caller is not authorized to read the group.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="key"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException">Called outside a workflow step context or on a stale attempt context.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> is cancelled.</exception>
    public Task<IReadOnlyList<JobJoinBranchResult<T>>> GetJoinBranchResultsAsync<T>(
        JobStepKey<T> key,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(key);
        AttemptState?.EnsureActive();

        if (WorkflowId is not { } workflowId || Type != JobType.TimeJob)
        {
            throw new InvalidOperationException("Fan-out branch results can only be read inside a workflow step.");
        }

        return ServiceScope
            .ServiceProvider.GetRequiredService<IInternalJobManager>()
            .ReadJoinBranchResultsAsync(workflowId, Id, TenantId, key, cancellationToken);
    }

    /// <summary>
    /// Reads a durable checkpoint previously saved for this logical job row via <see cref="SaveCheckpointAsync{T}"/>.
    /// </summary>
    /// <typeparam name="T">The expected checkpoint type.</typeparam>
    /// <param name="key">The checkpoint key to read.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>
    /// A <see cref="JobValue{T}"/> indicating whether the checkpoint is <see cref="JobValueAvailability.Available"/>,
    /// <see cref="JobValueAvailability.Incompatible"/> (without deserializing), or
    /// <see cref="JobValueAvailability.Missing"/>.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="key"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException">Called on a context without an active scheduler execution or on a stale attempt context.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> is cancelled.</exception>
    public Task<JobValue<T>> GetCheckpointAsync<T>(
        JobCheckpointKey<T> key,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(key);

        if (AttemptState is null)
        {
            throw new InvalidOperationException("Checkpoints require an active scheduled job execution context.");
        }

        AttemptState.EnsureActive();

        var ownerKind =
            Type == JobType.CronJobOccurrence ? JobValueOwnerKind.CronJobOccurrence : JobValueOwnerKind.TimeJob;

        return ServiceScope
            .ServiceProvider.GetRequiredService<IInternalJobManager>()
            .GetCheckpointAsync(ownerKind, Id, key, cancellationToken);
    }

    /// <summary>
    /// Durably replaces the checkpoint identified by <paramref name="key"/> for this logical job row in its own fenced
    /// transaction. Call serially and await each save; throws when the attempt loses its lease fence or context.
    /// </summary>
    /// <typeparam name="T">The checkpoint value type.</typeparam>
    /// <param name="key">The checkpoint key to save.</param>
    /// <param name="value">
    /// The checkpoint value to store. A <see langword="null"/> value is stored as JSON <see langword="null"/> and reads back as
    /// <see cref="JobValueAvailability.Available"/>.
    /// </param>
    /// <param name="cancellationToken">Cancels the save.</param>
    /// <exception cref="ArgumentNullException"><paramref name="key"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException">
    /// Called outside an active execution, on a stale attempt context, when the serialized value exceeds the configured
    /// max value bytes, or when the per-row checkpoint key limit is exceeded.
    /// </exception>
    /// <exception cref="OperationCanceledException">
    /// <paramref name="cancellationToken"/> is cancelled, or the attempt lost its lease fence while saving.
    /// </exception>
    public Task SaveCheckpointAsync<T>(JobCheckpointKey<T> key, T value, CancellationToken cancellationToken = default)
    {
        Argument.IsNotNull(key);

        if (AttemptState is not { } attemptState || attemptState.ClaimGeneration is not { } generation)
        {
            throw new InvalidOperationException("Checkpoints require an active scheduled job execution context.");
        }

        var payload = attemptState.SerializeValue(value);
        var ownerKind =
            Type == JobType.CronJobOccurrence ? JobValueOwnerKind.CronJobOccurrence : JobValueOwnerKind.TimeJob;
        var manager = ServiceScope.ServiceProvider.GetRequiredService<IInternalJobManager>();

        return attemptState.ExecuteSerializedWriteAsync(
            ct => manager.SaveCheckpointAsync(ownerKind, Id, generation, key.Name, key.Version, payload, ct),
            cancellationToken
        );
    }

    /// <summary>
    /// Durably registers an armed compensation undo for this forward workflow step before performing the external
    /// effect it undoes. Commits in its own fenced transaction; identical replays match idempotently, conflicting
    /// payload/policy for the same identity throws, and fence loss aborts the attempt.
    /// </summary>
    /// <typeparam name="TRequest">The undo request payload type.</typeparam>
    /// <param name="payload">The undo request payload.</param>
    /// <param name="cancellationToken">Cancels the durable registration.</param>
    /// <exception cref="ArgumentNullException"><paramref name="payload"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException">
    /// Called outside a forward workflow step, on a stale attempt context, when a conflicting registration already
    /// exists for the same identity, or when descriptor count or byte bounds are exceeded.
    /// </exception>
    /// <exception cref="OperationCanceledException">
    /// <paramref name="cancellationToken"/> is cancelled, or the attempt lost its lease fence.
    /// </exception>
    public Task RegisterCompensationAsync<TRequest>(TRequest payload, CancellationToken cancellationToken = default)
        where TRequest : notnull => RegisterCompensationAsync(payload, options: null, cancellationToken);

    /// <inheritdoc cref="RegisterCompensationAsync{TRequest}(TRequest, CancellationToken)"/>
    /// <param name="options">Optional compensation policy overrides, operation key, and attempt timeout.</param>
    public Task RegisterCompensationAsync<TRequest>(
        TRequest payload,
        JobCompensationOptions? options,
        CancellationToken cancellationToken = default
    )
        where TRequest : notnull
    {
        Argument.IsNotNull(payload);
        JobWorkflowNodeBuilder.ValidateCompensationOptions(options);

        if (
            AttemptState is not { } attemptState
            || attemptState.ClaimGeneration is not { } generation
            || WorkflowId is not { } workflowId
            || Type != JobType.TimeJob
            || IsCompensationJob
        )
        {
            throw new InvalidOperationException("Compensations can only be registered inside a forward workflow step.");
        }

        attemptState.EnsureForwardWorkflowStep("Compensations can only be registered inside a forward workflow step.");
        var manager = ServiceScope.ServiceProvider.GetRequiredService<IInternalJobManager>();

        return attemptState.ExecuteSerializedWriteAsync(
            ct =>
                manager.RegisterCompensationAsync(
                    workflowId,
                    Id,
                    generation,
                    typeof(TRequest),
                    payload,
                    jobType: null,
                    options,
                    Culture,
                    UICulture,
                    ct
                ),
            cancellationToken,
            "The job attempt lost its lease fence while registering a compensation."
        );
    }

    /// <summary>
    /// Durably registers an armed no-argument compensation undo for this forward workflow step before performing the
    /// external effect it undoes.
    /// </summary>
    /// <typeparam name="TJob">The no-arg <c>[Job]</c> class to run during rollback.</typeparam>
    /// <param name="cancellationToken">Cancels the durable registration.</param>
    public Task RegisterCompensationAsync<TJob>(CancellationToken cancellationToken = default)
        where TJob : IJob => RegisterCompensationAsync<TJob>(options: null, cancellationToken);

    /// <inheritdoc cref="RegisterCompensationAsync{TJob}(CancellationToken)"/>
    /// <param name="options">Optional compensation policy overrides, operation key, and attempt timeout.</param>
    public Task RegisterCompensationAsync<TJob>(
        JobCompensationOptions? options,
        CancellationToken cancellationToken = default
    )
        where TJob : IJob
    {
        JobWorkflowNodeBuilder.ValidateCompensationOptions(options);

        if (
            AttemptState is not { } attemptState
            || attemptState.ClaimGeneration is not { } generation
            || WorkflowId is not { } workflowId
            || Type != JobType.TimeJob
            || IsCompensationJob
        )
        {
            throw new InvalidOperationException("Compensations can only be registered inside a forward workflow step.");
        }

        attemptState.EnsureForwardWorkflowStep("Compensations can only be registered inside a forward workflow step.");
        var manager = ServiceScope.ServiceProvider.GetRequiredService<IInternalJobManager>();

        return attemptState.ExecuteSerializedWriteAsync(
            ct =>
                manager.RegisterCompensationAsync(
                    workflowId,
                    Id,
                    generation,
                    payloadType: null,
                    payload: null,
                    typeof(TJob),
                    options,
                    Culture,
                    UICulture,
                    ct
                ),
            cancellationToken,
            "The job attempt lost its lease fence while registering a compensation."
        );
    }

    /// <summary>
    /// Records an intentional non-retryable fatal failure verdict on this attempt and throws
    /// <see cref="JobFailedException"/>. Exception retry predicates are skipped even if middleware catches the
    /// exception or attempts to complete normally; accepted cancellation and lost lease fences still take precedence.
    /// </summary>
    /// <param name="reason">Non-blank failure reason; details are sanitized and bounded when persisted.</param>
    /// <exception cref="ArgumentException"><paramref name="reason"/> is <see langword="null"/>, empty, or whitespace.</exception>
    /// <exception cref="JobFailedException">Always thrown to abort the handler.</exception>
    [DoesNotReturn]
    public void Fail(string reason)
    {
        Argument.IsNotNullOrWhiteSpace(reason);

        if (AttemptState is not null)
        {
            throw AttemptState.RecordIntentionalFailure(reason);
        }

        throw new JobFailedException(reason);
    }

    internal void SetServiceScope(AsyncServiceScope serviceScope)
    {
        ServiceScope = serviceScope;
    }
}
