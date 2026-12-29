// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using Headless.Checks;
using Headless.Fencing;
using Headless.Jobs.Internal;
using Headless.Sql;

namespace Headless.Jobs;

/// <summary>
/// Compensation: arming and registering undo work, rolling a workflow back in rounds, the termination drain that starts
/// a rollback, and the operator repairs of a rollback that failed.
/// </summary>
internal sealed partial class RelationalJobPersistenceProvider
{
    public Task<JobCompensationArmOutcome> ArmStaticCompensationAsync(
        FencedRow<Guid> stepRow,
        Guid workflowId,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(stepRow);

        return _runner.TransactionAsync(
            "jobs.arm-compensation",
            async (session, ct) =>
            {
                // The instance comes first, so arming queues behind a cancellation, drain, or completion.
                var instance = await session.LockInstanceAsync(workflowId, ct).ConfigureAwait(false);

                if (instance is null)
                {
                    return JobCompensationArmOutcome.FenceLost;
                }

                var now = await _StoreNowAsync(session, ct).ConfigureAwait(false);

                if (_IsPastDeadline(instance, now))
                {
                    var alive = await _IsStepOwnedByClaimAsync(
                            session,
                            instance,
                            stepRow.Key,
                            stepRow.Generation,
                            claimOwner: null,
                            now,
                            ct
                        )
                        .ConfigureAwait(false);

                    return alive ? JobCompensationArmOutcome.DeadlineExpired : JobCompensationArmOutcome.FenceLost;
                }

                if (
                    instance is not { Status: JobWorkflowStatus.Running, EndReason: null }
                    || !await _FenceRunningStepAsync(session, stepRow, workflowId, claimOwner: null, now, ct)
                        .ConfigureAwait(false)
                )
                {
                    return JobCompensationArmOutcome.FenceLost;
                }

                var table = Tables.CompensationDescriptors;
                await using var arm = session.Command(
                    $"UPDATE {table.Sql} SET {table.IsArmed} = {Tables.True}, {table.ArmedAt} = @now "
                        + $"WHERE {table.WorkflowId} = @workflowId AND {table.StepId} = @stepId "
                        + $"AND {table.IsStatic} = {Tables.True} AND {table.IsArmed} = {Tables.False}"
                );
                var armed = await arm.Instant("now", now)
                    .Guid("workflowId", workflowId)
                    .Guid("stepId", stepRow.Key)
                    .ExecuteAsync(ct)
                    .ConfigureAwait(false);

                return armed > 0 ? JobCompensationArmOutcome.Armed : JobCompensationArmOutcome.AlreadyArmed;
            },
            cancellationToken
        );
    }

    public Task<JobCompensationRegistrationResult> RegisterWorkflowCompensationAsync(
        JobCompensationRegistrationRequest request,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(request);

        return _WorkflowWriteAsync(
            "jobs.register-compensation",
            (session, ct) => _RegisterCompensationAsync(session, request, ct),
            cancellationToken
        );
    }

    public Task<WorkflowRepairResult> ResumeWorkflowCompensationAsync(
        Guid workflowId,
        JobWorkflowRepair repair,
        string? callerTenantId,
        bool rejectCrossTenant,
        CancellationToken cancellationToken = default
    )
    {
        return _RepairWorkflowAsync(
            "jobs.resume-compensation",
            workflowId,
            repair,
            callerTenantId,
            rejectCrossTenant,
            (session, context, ct) => _ResumeCompensationAsync(session, context, repair, ct),
            cancellationToken
        );
    }

    public Task<WorkflowRepairResult> SkipWorkflowCompensationAsync(
        Guid workflowId,
        Guid compensationJobId,
        JobWorkflowRepair repair,
        string? callerTenantId,
        bool rejectCrossTenant,
        CancellationToken cancellationToken = default
    )
    {
        return _RepairWorkflowAsync(
            "jobs.skip-compensation",
            workflowId,
            repair,
            callerTenantId,
            rejectCrossTenant,
            (session, context, ct) => _SkipCompensationAsync(session, context, compensationJobId, repair, ct),
            cancellationToken
        );
    }

    public Task<WorkflowRepairResult> ResolveWorkflowAsync(
        Guid workflowId,
        JobWorkflowRepair repair,
        string? callerTenantId,
        bool rejectCrossTenant,
        CancellationToken cancellationToken = default
    )
    {
        return _RepairWorkflowAsync(
            "jobs.resolve-workflow",
            workflowId,
            repair,
            callerTenantId,
            rejectCrossTenant,
            (session, context, ct) => _ResolveCompensationAsync(session, context, repair, ct),
            cancellationToken
        );
    }

    #region Arm and register

    private static bool _IsPastDeadline(LockedWorkflowInstance instance, DateTimeOffset now)
    {
        return instance.EndReason == JobWorkflowEndReason.Deadline
            || (
                instance is { Status: JobWorkflowStatus.Running, EndReason: null }
                && instance.DeadlineAt is { } deadlineAt
                && now >= deadlineAt
            );
    }

    // Whether the caller's claim still runs the forward step, judged without writing it. A step the deadline drain
    // already asked to stop still counts.
    private async Task<bool> _IsStepOwnedByClaimAsync(
        JobsSession session,
        LockedWorkflowInstance instance,
        Guid stepId,
        long claimGeneration,
        string? claimOwner,
        DateTimeOffset now,
        CancellationToken cancellationToken
    )
    {
        var table = Tables.TimeJobs;
        await using var command = session.Command(
            $"SELECT {table.Status}, {table.CancelRequested}, {table.LeaseState}, {table.LeaseGeneration}, "
                + $"{table.LeaseExpiresAt}, {table.LeaseHolder} FROM {table.Sql} WHERE {table.Id} = @id "
                + $"AND {table.WorkflowId} = @workflowId AND {table.CompensationForStepId} IS NULL"
        );
        var steps = await command
            .Guid("id", stepId)
            .Guid("workflowId", instance.Id)
            .ReadAsync(
                static reader =>
                {
                    var row = new JobsRowReader(reader);

                    return (
                        Status: row.Enum<JobStatus>(),
                        CancelRequested: row.Boolean(),
                        LeaseState: (RowLeaseState)row.Int16(),
                        Generation: row.Int64(),
                        ExpiresAt: row.NullableInstant(),
                        Holder: row.NullableString()
                    );
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        if (steps.Count == 0)
        {
            return false;
        }

        var (status, cancelRequested, leaseState, generation, expiresAt, holder) = steps[0];

        return status == JobStatus.InProgress
            && (instance.EndReason == JobWorkflowEndReason.Deadline || !cancelRequested)
            && leaseState == RowLeaseState.Active
            && generation == claimGeneration
            && expiresAt > now
            && (claimOwner is null || string.Equals(holder, claimOwner, StringComparison.Ordinal));
    }

    // Writes the running step under the caller's lease generation, which holds it until the transaction ends.
    private async Task<bool> _FenceRunningStepAsync(
        JobsSession session,
        FencedRow<Guid> stepRow,
        Guid workflowId,
        string? claimOwner,
        DateTimeOffset now,
        CancellationToken cancellationToken
    )
    {
        var table = Tables.TimeJobs;
        var leases = Tables.TimeJobLeases;
        var set = JobsRowSet.For(Tables, table);
        set.Value(table.UpdatedAt, (command, name) => command.Instant(name, now));
        var workflow = set.Parameter((command, name) => command.Guid(name, workflowId));
        var condition =
            $"{table.Status} = {_Literal(JobStatus.InProgress)} AND {table.WorkflowId} = {workflow} "
            + $"AND {table.CompensationForStepId} IS NULL AND {table.CancelRequested} = {Tables.False}";

        if (claimOwner is { Length: > 0 })
        {
            var holder = set.Parameter((command, name) => command.Text(name, claimOwner));
            condition += $" AND {table.LeaseHolder} = {holder}";
        }

        var written = await FencedRows
            .WriteAsync<Guid, bool>(
                leases,
                session.Connection,
                session.Transaction!,
                JobsClaimedWrite.On(leases, stepRow),
                set.ToWrite(condition),
                static (_, _) => ValueTask.FromResult(true),
                cancellationToken
            )
            .ConfigureAwait(false);

        return written.IsAccepted;
    }

    private async Task<WriteVerdict<JobCompensationRegistrationResult>> _RegisterCompensationAsync(
        JobsSession session,
        JobCompensationRegistrationRequest request,
        CancellationToken cancellationToken
    )
    {
        var instance = await session.LockInstanceAsync(request.WorkflowId, cancellationToken).ConfigureAwait(false);

        if (instance is null)
        {
            return refused(JobCompensationRegistrationOutcome.FenceLost);
        }

        var now = await _StoreNowAsync(session, cancellationToken).ConfigureAwait(false);

        if (_IsPastDeadline(instance, now))
        {
            var alive = await _IsStepOwnedByClaimAsync(
                    session,
                    instance,
                    request.StepId,
                    request.ClaimGeneration,
                    request.ClaimOwner,
                    now,
                    cancellationToken
                )
                .ConfigureAwait(false);

            return refused(
                alive
                    ? JobCompensationRegistrationOutcome.DeadlineExpired
                    : JobCompensationRegistrationOutcome.FenceLost
            );
        }

        var stepRow = new FencedRow<Guid>(Tables.TimeJobLeases.Name, request.StepId, request.ClaimGeneration);

        if (
            instance is not { Status: JobWorkflowStatus.Running, EndReason: null }
            || !await _FenceRunningStepAsync(
                    session,
                    stepRow,
                    request.WorkflowId,
                    request.ClaimOwner,
                    now,
                    cancellationToken
                )
                .ConfigureAwait(false)
        )
        {
            return refused(JobCompensationRegistrationOutcome.FenceLost);
        }

        // Writing the instance makes two registrations on one workflow conflict under a snapshot isolation level too.
        await _RestampInstanceAsync(session, request.WorkflowId, cancellationToken).ConfigureAwait(false);

        var table = Tables.CompensationDescriptors;
        var candidates = await _ReadDescriptorsAsync(
                session,
                $"{table.WorkflowId} = @workflowId AND {table.StepId} = @stepId AND {table.Function} = @function "
                    + $"AND {table.HasExplicitOperationKey} = @explicitKey AND {table.OperationKey} = @operationKey",
                command =>
                    command
                        .Guid("workflowId", request.WorkflowId)
                        .Guid("stepId", request.StepId)
                        .Text("function", request.Function)
                        .Bool("explicitKey", request.HasExplicitOperationKey)
                        .Text("operationKey", request.OperationKey),
                includeRequest: false,
                cancellationToken
            )
            .ConfigureAwait(false);

        // Compared again here, ordinally, so the answer does not depend on the database collation.
        var existing = candidates.Find(candidate =>
            string.Equals(candidate.Function, request.Function, StringComparison.Ordinal)
            && string.Equals(candidate.OperationKey, request.OperationKey, StringComparison.Ordinal)
        );

        if (existing is not null)
        {
            if (!_MatchesRegistration(existing, request))
            {
                return refused(
                    JobCompensationRegistrationOutcome.Conflict,
                    $"Conflicting compensation registration for step '{request.StepId:D}', function '{request.Function}': payload or frozen policy differs from the existing registration."
                );
            }

            if (!existing.IsArmed)
            {
                await using var arm = session.Command(
                    $"UPDATE {table.Sql} SET {table.IsArmed} = {Tables.True}, {table.ArmedAt} = @now "
                        + $"WHERE {table.Id} = @id AND {table.IsArmed} = {Tables.False}"
                );
                await arm.Instant("now", now)
                    .Guid("id", existing.Id)
                    .ExecuteAsync(cancellationToken)
                    .ConfigureAwait(false);
            }

            return accepted(JobCompensationRegistrationOutcome.Replayed);
        }

        var (workflowCount, workflowBytes, stepCount, maxOrdinal) = await _ReadCompensationTotalsAsync(
                session,
                request.WorkflowId,
                request.StepId,
                cancellationToken
            )
            .ConfigureAwait(false);

        if (stepCount >= request.MaxCompensationsPerStep)
        {
            return refused(
                JobCompensationRegistrationOutcome.LimitExceeded,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Step '{request.StepId:D}' already has the maximum of {request.MaxCompensationsPerStep} compensation descriptors."
                )
            );
        }

        if (workflowCount >= request.MaxCompensationsPerWorkflow)
        {
            return refused(
                JobCompensationRegistrationOutcome.LimitExceeded,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Workflow '{request.WorkflowId:D}' already has the maximum of {request.MaxCompensationsPerWorkflow} compensation descriptors."
                )
            );
        }

        if (workflowBytes + request.RequestPayloadBytes > request.MaxWorkflowCompensationBytes)
        {
            return refused(
                JobCompensationRegistrationOutcome.LimitExceeded,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Workflow '{request.WorkflowId:D}' compensation descriptors would exceed the maximum of {request.MaxWorkflowCompensationBytes} bytes."
                )
            );
        }

        await _InsertCompensationDescriptorAsync(
                session,
                new JobCompensationDescriptorEntity
                {
                    Id = guidGenerator.Create(),
                    WorkflowId = request.WorkflowId,
                    StepId = request.StepId,
                    // Ordinal 0 belongs to the static compensation, so registrations start at 1.
                    Ordinal = Math.Max(0, maxOrdinal) + 1,
                    IsStatic = false,
                    IsArmed = true,
                    ArmedAt = now,
                    Function = request.Function,
                    ContractVersion = request.ContractVersion,
                    HasExplicitOperationKey = request.HasExplicitOperationKey,
                    OperationKey = request.OperationKey,
                    Request = request.Request,
                    RequestDigest = request.RequestDigest,
                    RequestPayloadBytes = request.RequestPayloadBytes,
                    Description = request.Description,
                    Retries = request.Retries,
                    RetryDelays = request.RetryDelays,
                    Culture = request.Culture,
                    UICulture = request.UICulture,
                    AttemptTimeoutTicks = request.AttemptTimeoutTicks,
                    State = JobCompensationDescriptorState.Pending,
                    CreatedAt = now,
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        return accepted(JobCompensationRegistrationOutcome.Registered);

        static WriteVerdict<JobCompensationRegistrationResult> refused(
            JobCompensationRegistrationOutcome outcome,
            string? message = null
        )
        {
            return new(Commit: false, new JobCompensationRegistrationResult { Outcome = outcome, Message = message });
        }

        static WriteVerdict<JobCompensationRegistrationResult> accepted(JobCompensationRegistrationOutcome outcome)
        {
            return new(Commit: true, new JobCompensationRegistrationResult { Outcome = outcome });
        }
    }

    private static bool _MatchesRegistration(
        JobCompensationDescriptorEntity existing,
        JobCompensationRegistrationRequest request
    )
    {
        var sameDelays =
            existing.RetryDelays is null || request.RetryDelays is null
                ? existing.RetryDelays is null && request.RetryDelays is null
                : existing.RetryDelays.AsSpan().SequenceEqual(request.RetryDelays);

        return sameDelays
            && string.Equals(existing.ContractVersion, request.ContractVersion, StringComparison.Ordinal)
            && string.Equals(existing.RequestDigest, request.RequestDigest, StringComparison.Ordinal)
            && existing.Retries == request.Retries
            && existing.AttemptTimeoutTicks == request.AttemptTimeoutTicks
            && string.Equals(existing.Description, request.Description, StringComparison.Ordinal)
            && string.Equals(existing.Culture, request.Culture, StringComparison.Ordinal)
            && string.Equals(existing.UICulture, request.UICulture, StringComparison.Ordinal);
    }

    private async Task<(
        long WorkflowCount,
        long WorkflowBytes,
        long StepCount,
        int MaxOrdinal
    )> _ReadCompensationTotalsAsync(
        JobsSession session,
        Guid workflowId,
        Guid stepId,
        CancellationToken cancellationToken
    )
    {
        var table = Tables.CompensationDescriptors;
        await using var command = session.Command(
            $"SELECT COUNT(*), COALESCE(SUM(CAST({table.RequestPayloadBytes} AS BIGINT)), 0), "
                + $"COALESCE(SUM(CASE WHEN {table.StepId} = @stepId THEN 1 ELSE 0 END), 0), "
                + $"COALESCE(MAX(CASE WHEN {table.StepId} = @stepId THEN {table.Ordinal} END), 0) "
                + $"FROM {table.Sql} WHERE {table.WorkflowId} = @workflowId"
        );
        var rows = await command
            .Guid("stepId", stepId)
            .Guid("workflowId", workflowId)
            .ReadAsync(
                static reader =>
                    (
                        WorkflowCount: Convert.ToInt64(reader.GetValue(0), CultureInfo.InvariantCulture),
                        WorkflowBytes: Convert.ToInt64(reader.GetValue(1), CultureInfo.InvariantCulture),
                        StepCount: Convert.ToInt64(reader.GetValue(2), CultureInfo.InvariantCulture),
                        MaxOrdinal: Convert.ToInt32(reader.GetValue(3), CultureInfo.InvariantCulture)
                    ),
                cancellationToken
            )
            .ConfigureAwait(false);

        return rows[0];
    }

    #endregion

    #region Descriptors

    private async Task _RestampInstanceAsync(JobsSession session, Guid workflowId, CancellationToken cancellationToken)
    {
        var table = Tables.WorkflowInstances;
        await using var update = session.Command(
            $"UPDATE {table.Sql} SET {table.ChangedAt} = {Dialect.NextChangeMarker(table.ChangedAt)} "
                + $"WHERE {table.Id} = @id"
        );
        await update.Guid("id", workflowId).ExecuteAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<List<JobCompensationDescriptorEntity>> _ReadDescriptorsAsync(
        JobsSession session,
        string condition,
        Action<JobsCommand> bind,
        bool includeRequest,
        CancellationToken cancellationToken
    )
    {
        var table = Tables.CompensationDescriptors;
        // The payload can be large, so reads that only plan or compare leave it behind.
        var columns = includeRequest
            ? table.ColumnList
            : table.ColumnList.Replace(table.Request, "NULL AS " + table.Request, StringComparison.Ordinal);

        await using var command = session.Command(
            $"SELECT {columns} FROM {table.Sql} WHERE {condition} ORDER BY {table.StepId}, {table.Ordinal}"
        );
        bind(command);

        return await command.ReadAsync(JobsRows.CompensationDescriptor, cancellationToken).ConfigureAwait(false);
    }

    private Task<List<JobCompensationDescriptorEntity>> _ReadWorkflowDescriptorsAsync(
        JobsSession session,
        Guid workflowId,
        CancellationToken cancellationToken
    )
    {
        return _ReadDescriptorsAsync(
            session,
            $"{Tables.CompensationDescriptors.WorkflowId} = @workflowId",
            command => command.Guid("workflowId", workflowId),
            includeRequest: false,
            cancellationToken
        );
    }

    private async Task _InsertCompensationDescriptorAsync(
        JobsSession session,
        JobCompensationDescriptorEntity descriptor,
        CancellationToken cancellationToken
    )
    {
        var table = Tables.CompensationDescriptors;
        await using var insert = session.Command(
            $"INSERT INTO {table.Sql} ({table.ColumnList}) VALUES (@id, @workflowId, @stepId, @ordinal, @isStatic, "
                + "@isArmed, @armedAt, @function, @contractVersion, @explicitKey, @operationKey, @request, "
                + "@requestDigest, @requestPayloadBytes, @description, @retries, @retryDelays, @culture, @uiCulture, "
                + "@attemptTimeoutTicks, @state, @undoJobId, @waivedBy, @waivedReason, @waivedAt, @createdAt)"
        );
        await insert
            .Guid("id", descriptor.Id)
            .Guid("workflowId", descriptor.WorkflowId)
            .Guid("stepId", descriptor.StepId)
            .Int32("ordinal", descriptor.Ordinal)
            .Bool("isStatic", descriptor.IsStatic)
            .Bool("isArmed", descriptor.IsArmed)
            .Instant("armedAt", descriptor.ArmedAt)
            .Text("function", JobContract.ValidateName(descriptor.Function))
            .Text("contractVersion", JobContract.ValidateVersion(descriptor.ContractVersion))
            .Bool("explicitKey", descriptor.HasExplicitOperationKey)
            .Text("operationKey", descriptor.OperationKey)
            .Binary("request", descriptor.Request)
            .Text("requestDigest", descriptor.RequestDigest)
            .Int32("requestPayloadBytes", descriptor.RequestPayloadBytes)
            .Text("description", descriptor.Description)
            .Int32("retries", descriptor.Retries)
            .Delays("retryDelays", descriptor.RetryDelays)
            .Text("culture", descriptor.Culture)
            .Text("uiCulture", descriptor.UICulture)
            .Int64("attemptTimeoutTicks", descriptor.AttemptTimeoutTicks)
            .Enum<JobCompensationDescriptorState>("state", descriptor.State)
            .Guid("undoJobId", descriptor.UndoJobId)
            .Text("waivedBy", descriptor.WaivedBy)
            .Text("waivedReason", descriptor.WaivedReason)
            .Instant("waivedAt", descriptor.WaivedAt)
            .Instant("createdAt", descriptor.CreatedAt)
            .ExecuteAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task _SetDescriptorStateAsync(
        JobsSession session,
        List<Guid> descriptorIds,
        JobCompensationDescriptorState state,
        CancellationToken cancellationToken
    )
    {
        var table = Tables.CompensationDescriptors;

        foreach (var chunk in descriptorIds.Chunk(_IdChunkSize))
        {
            await using var update = session.Command(
                $"UPDATE {table.Sql} SET {table.State} = {_Literal(state)} "
                    + $"WHERE {Dialect.InList(table.Id, "ids", SqlColumnType.Guid)}"
            );
            await update.Ids("ids", chunk).ExecuteAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    #endregion

    #region Rollback rounds

    // Moves a running workflow into its first rollback round.
    private async Task _StartCompensationAsync(
        JobsSession session,
        LockedWorkflowInstance instance,
        JobWorkflowEndReason? endReason,
        IReadOnlyList<JobCompensationDescriptorEntity> ready,
        Dictionary<Guid, string?> stepNames,
        DateTimeOffset now,
        CancellationToken cancellationToken
    )
    {
        await _EnterCompensationRoundAsync(
                session,
                instance,
                endReason,
                round: 1,
                JobWorkflowEventKind.CompensationStarted,
                ready,
                stepNames,
                now,
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    private Task _PublishNextCompensationRoundAsync(
        JobsSession session,
        LockedWorkflowInstance instance,
        int round,
        IReadOnlyList<JobCompensationDescriptorEntity> ready,
        Dictionary<Guid, string?> stepNames,
        DateTimeOffset now,
        CancellationToken cancellationToken
    )
    {
        return _EnterCompensationRoundAsync(
            session,
            instance,
            instance.EndReason,
            round,
            JobWorkflowEventKind.CompensationRoundPublished,
            ready,
            stepNames,
            now,
            cancellationToken
        );
    }

    // Publishes one undo job for each ready descriptor, under the instance revision that names the round.
    private async Task _EnterCompensationRoundAsync(
        JobsSession session,
        LockedWorkflowInstance instance,
        JobWorkflowEndReason? endReason,
        int round,
        JobWorkflowEventKind kind,
        IReadOnlyList<JobCompensationDescriptorEntity> ready,
        Dictionary<Guid, string?> stepNames,
        DateTimeOffset now,
        CancellationToken cancellationToken
    )
    {
        var revision = instance.Revision + 1;
        await session
            .UpdateInstanceStateAsync(
                instance.Id,
                instance.Status,
                JobWorkflowStatus.Compensating,
                endReason,
                round,
                revision,
                finalize: false,
                now,
                cancellationToken
            )
            .ConfigureAwait(false);

        var table = Tables.CompensationDescriptors;
        var readyIds = ready.Select(static descriptor => descriptor.Id).ToArray();
        var descriptors =
            readyIds.Length == 0
                ? []
                : await _ReadDescriptorsAsync(
                        session,
                        Dialect.InList(table.Id, "ids", SqlColumnType.Guid),
                        command => command.Ids("ids", readyIds),
                        includeRequest: true,
                        cancellationToken
                    )
                    .ConfigureAwait(false);
        var undoJobs = descriptors.ConvertAll(descriptor => new TimeJobEntity
        {
            Id = guidGenerator.Create(),
            Function = descriptor.Function,
            ContractVersion = descriptor.ContractVersion,
            Request = descriptor.Request,
            Description = descriptor.Description,
            Retries = descriptor.Retries,
            RetryDelays = descriptor.RetryDelays,
            OnNodeDeath = NodeDeathPolicy.Retry,
            TenantId = instance.TenantId,
            CorrelationId = instance.CorrelationId,
            CausationId = descriptor.StepId.ToString("D"),
            Culture = descriptor.Culture,
            UICulture = descriptor.UICulture,
            WorkflowId = instance.Id,
            StepName = stepNames.GetValueOrDefault(descriptor.StepId),
            CompensationForStepId = descriptor.StepId,
            CompensationOrdinal = descriptor.Ordinal,
            CompensationRound = round,
            CompensationAttemptTimeoutTicks = descriptor.AttemptTimeoutTicks,
            Status = JobStatus.Idle,
            ScheduledAt = now,
            EligibleAt = now,
            CreatedAt = now,
            UpdatedAt = now,
        });

        await session.InsertTimeJobsAsync(undoJobs, cancellationToken).ConfigureAwait(false);

        for (var i = 0; i < descriptors.Count; i++)
        {
            await using var update = session.Command(
                $"UPDATE {table.Sql} SET {table.State} = {_Literal(JobCompensationDescriptorState.Scheduled)}, "
                    + $"{table.UndoJobId} = @undoJobId WHERE {table.Id} = @id"
            );
            await update
                .Guid("undoJobId", undoJobs[i].Id)
                .Guid("id", descriptors[i].Id)
                .ExecuteAsync(cancellationToken)
                .ConfigureAwait(false);
        }

        await session
            .AppendEventAsync(
                new JobWorkflowEventEntity
                {
                    WorkflowId = instance.Id,
                    Revision = revision,
                    Kind = kind,
                    Status = JobWorkflowStatus.Compensating,
                    EndReason = endReason,
                    CompensationRound = round,
                    OccurredAt = now,
                },
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    #endregion

    #region Termination drain

    // Ends a running workflow for a cancellation or its deadline: instance, then members in id order, then the
    // completion row, then signal keys. A refusal can follow writes, so the caller rolls a refused drain back.
    private async Task<WorkflowCancellationResult> _DrainWorkflowAsync(
        JobsSession session,
        WorkflowDrain drain,
        CancellationToken cancellationToken
    )
    {
        var workflowId = drain.WorkflowId;
        var endReason = drain.Reason;
        var instance = drain.LockedInstance
            ?? await session.LockInstanceAsync(workflowId, cancellationToken).ConfigureAwait(false);

        if (
            instance is not { Status: JobWorkflowStatus.Running, EndReason: null }
            || (
                drain.LockedInstance is null
                && !JobContract.IsWorkflowTenantAllowed(
                    instance.TenantId,
                    drain.CallerTenantId,
                    drain.RejectCrossTenant
                )
            )
        )
        {
            return WorkflowCancellationResult.Refused;
        }

        var now = await _StoreNowAsync(session, cancellationToken).ConfigureAwait(false);

        // Past the deadline the workflow ends for its deadline, so a cancellation no longer applies.
        if (endReason == JobWorkflowEndReason.Cancellation && now >= instance.DeadlineAt)
        {
            return WorkflowCancellationResult.Refused;
        }

        if (drain.LockedInstance is null && OnCancelWorkflowBeforeMemberLock is { } hook)
        {
            await hook(drain.RetryAttempt).ConfigureAwait(false);
        }

        var members = drain.LockedMembers
            ?? await _LockUnfinishedMembersAsync(session, workflowId, cancellationToken).ConfigureAwait(false);

        if (members.Count == 0)
        {
            return WorkflowCancellationResult.Refused;
        }

        Guid[] idleIds = [.. members.Where(static m => m.Status == JobStatus.Idle).Select(static m => m.Id)];
        Guid[] askedIds =
        [
            .. members.Where(static m => m.Status != JobStatus.Idle && !m.CancelRequested).Select(static m => m.Id),
        ];
        Guid[] activeIds = [.. members.Where(static m => m.Status != JobStatus.Idle).Select(static m => m.Id)];

        await _CancelMembersAsync(session, idleIds, settle: true, now, cancellationToken).ConfigureAwait(false);
        await _CancelMembersAsync(session, askedIds, settle: false, now, cancellationToken).ConfigureAwait(false);

        if (activeIds.Length > 0)
        {
            await _CapWorkflowMemberLeasesAsync(session, activeIds, cancellationToken).ConfigureAwait(false);

            if (
                !await _ReleaseOrRearmCompletionAsync(session, drain, rearm: false, now, cancellationToken)
                    .ConfigureAwait(false)
            )
            {
                return WorkflowCancellationResult.Refused;
            }

            var revision = instance.Revision + 1;
            await session
                .UpdateInstanceStateAsync(
                    workflowId,
                    JobWorkflowStatus.Running,
                    JobWorkflowStatus.Running,
                    endReason,
                    instance.CurrentCompensationRound,
                    revision,
                    finalize: false,
                    now,
                    cancellationToken
                )
                .ConfigureAwait(false);
            await session
                .AppendEventAsync(
                    new JobWorkflowEventEntity
                    {
                        WorkflowId = workflowId,
                        Revision = revision,
                        Kind =
                            endReason == JobWorkflowEndReason.Deadline
                                ? JobWorkflowEventKind.DeadlineExceeded
                                : JobWorkflowEventKind.CancelRequested,
                        Status = JobWorkflowStatus.Running,
                        EndReason = endReason,
                        OccurredAt = now,
                    },
                    cancellationToken
                )
                .ConfigureAwait(false);
            await _CloseSignalKeysForWorkflowAsync(session, workflowId, cancellationToken).ConfigureAwait(false);

            return new WorkflowCancellationResult { Accepted = true, CancelledIds = idleIds };
        }

        // Nothing is running, so the workflow is decided here rather than by a later completion pass.
        return await _EndIdleWorkflowAsync(session, drain, instance, idleIds, now, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<WorkflowCancellationResult> _EndIdleWorkflowAsync(
        JobsSession session,
        WorkflowDrain drain,
        LockedWorkflowInstance instance,
        Guid[] cancelledIds,
        DateTimeOffset now,
        CancellationToken cancellationToken
    )
    {
        var endReason = drain.Reason;
        var descriptors = await _ReadWorkflowDescriptorsAsync(session, instance.Id, cancellationToken)
            .ConfigureAwait(false);

        if (descriptors.Exists(static d => d.IsArmed && d.State == JobCompensationDescriptorState.Pending))
        {
            var members = await _ReadCompletionMembersAsync(session, instance.Id, cancellationToken)
                .ConfigureAwait(false);
            List<CompletionMember> forward = [.. members.Where(static m => m.CompensationForStepId is null)];
            var plan = JobWorkflowCompensationPlanner.PlanNextRound(_ForwardProjections(forward), descriptors);

            if (plan.HasInvariantViolation)
            {
                if (!await _SettleCompletionForDrainAsync(session, drain, now, cancellationToken).ConfigureAwait(false))
                {
                    return WorkflowCancellationResult.Refused;
                }

                await _FailCompensationAsync(
                        session,
                        instance,
                        endReason,
                        now,
                        targetJobId: null,
                        round: null,
                        plan.InvariantDiagnostic,
                        cancellationToken
                    )
                    .ConfigureAwait(false);
                await _CloseSignalKeysForWorkflowAsync(session, instance.Id, cancellationToken).ConfigureAwait(false);

                return new WorkflowCancellationResult
                {
                    Accepted = true,
                    CancelledIds = cancelledIds,
                    InstanceTransitioned = true,
                };
            }

            if (
                !await _ReleaseOrRearmCompletionAsync(session, drain, rearm: true, now, cancellationToken)
                    .ConfigureAwait(false)
            )
            {
                return WorkflowCancellationResult.Refused;
            }

            await _StartCompensationAsync(
                    session,
                    instance,
                    endReason,
                    plan.ReadyDescriptors,
                    _StepNames(forward),
                    now,
                    cancellationToken
                )
                .ConfigureAwait(false);
            await _CloseSignalKeysForWorkflowAsync(session, instance.Id, cancellationToken).ConfigureAwait(false);

            return new WorkflowCancellationResult
            {
                Accepted = true,
                CancelledIds = cancelledIds,
                InstanceTransitioned = true,
                PublishedCompensationRound = 1,
                WakeScheduler = true,
            };
        }

        var finalStatus =
            endReason == JobWorkflowEndReason.Cancellation ? JobWorkflowStatus.Cancelled : JobWorkflowStatus.Failed;

        if (!await _SettleCompletionForDrainAsync(session, drain, now, cancellationToken).ConfigureAwait(false))
        {
            return WorkflowCancellationResult.Refused;
        }

        await _FinishWorkflowAsync(
                session,
                instance,
                JobWorkflowStatus.Running,
                finalStatus,
                endReason,
                round: null,
                now,
                cancellationToken
            )
            .ConfigureAwait(false);
        await _CloseSignalKeysForWorkflowAsync(session, instance.Id, cancellationToken).ConfigureAwait(false);

        return new WorkflowCancellationResult
        {
            Accepted = true,
            CancelledIds = cancelledIds,
            InstanceTransitioned = true,
            FinalStatus = finalStatus,
            RootFunction = instance.RootFunction,
        };
    }

    // An idle member ends here; a claimed one is only asked to stop.
    private async Task _CancelMembersAsync(
        JobsSession session,
        Guid[] ids,
        bool settle,
        DateTimeOffset now,
        CancellationToken cancellationToken
    )
    {
        var table = Tables.TimeJobs;

        foreach (var chunk in ids.Chunk(_IdChunkSize))
        {
            var set = JobsRowSet.For(Tables, table);
            var at = set.Parameter((command, name) => command.Instant(name, now));
            set.Expression(table.CancelRequested, Tables.True)
                .Expression(table.CancelRequestedAt, at)
                .Expression(table.UpdatedAt, at);

            if (settle)
            {
                set.Expression(table.Status, _Literal(JobStatus.Cancelled))
                    .Null(table.AttemptStartedAt)
                    .Expression(table.ExecutedAt, at)
                    .EndLease(table, RowLeaseState.Revoked);
            }

            await using var update = session.Command(
                $"UPDATE {table.Sql} SET {set.Assignments()} WHERE {set.InIds(table.Id, chunk)}"
            );
            set.Bind(update);
            await update.ExecuteAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    // A drain run by the completion job hands that job back under its claim; any other drain makes the completion row
    // runnable where it is.
    private async Task<bool> _ReleaseOrRearmCompletionAsync(
        JobsSession session,
        WorkflowDrain drain,
        bool rearm,
        DateTimeOffset now,
        CancellationToken cancellationToken
    )
    {
        if (drain.CompletionRow is { } completionRow)
        {
            return await _ReleaseCompletionRowAsync(session, completionRow, dueAt: now, cancellationToken)
                .ConfigureAwait(false);
        }

        if (rearm)
        {
            await _RearmCompletionRowAsync(session, drain.WorkflowId, now, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await _BringFutureWorkflowCompletionsForwardAsync(session, [drain.WorkflowId], cancellationToken)
                .ConfigureAwait(false);
        }

        return true;
    }

    private async Task<bool> _SettleCompletionForDrainAsync(
        JobsSession session,
        WorkflowDrain drain,
        DateTimeOffset now,
        CancellationToken cancellationToken
    )
    {
        if (drain.CompletionRow is { } completionRow)
        {
            return await _SettleCompletionRowAsync(session, completionRow, cancellationToken).ConfigureAwait(false);
        }

        await _CloseCompletionRowAsync(session, drain.WorkflowId, now, cancellationToken).ConfigureAwait(false);

        return true;
    }

    // Ends the completion row nobody claimed here, so it never fires.
    private async Task _CloseCompletionRowAsync(
        JobsSession session,
        Guid workflowId,
        DateTimeOffset now,
        CancellationToken cancellationToken
    )
    {
        var table = Tables.TimeJobs;
        var set = JobsRowSet.For(Tables, table);
        var at = set.Parameter((command, name) => command.Instant(name, now));
        set.Expression(table.Status, _Literal(JobStatus.Succeeded))
            .Expression(table.ExecutedAt, at)
            .EndLease(table, RowLeaseState.Revoked)
            .Expression(table.UpdatedAt, at);

        await using var update = session.Command(
            $"""
            UPDATE {table.Sql}
            SET {set.Assignments()}
            WHERE {table.WorkflowId} = @workflowId
                AND {table.Function} = '{JobContract.WorkflowCompletionFunction}'
                AND {table.Status} <> {_Literal(JobStatus.Succeeded)}
            """
        );
        set.Bind(update);
        await update.Guid("workflowId", workflowId).ExecuteAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task _RearmCompletionRowAsync(
        JobsSession session,
        Guid workflowId,
        DateTimeOffset now,
        CancellationToken cancellationToken
    )
    {
        var table = Tables.TimeJobs;
        var set = JobsRowSet.For(Tables, table);
        var at = set.Parameter((command, name) => command.Instant(name, now));
        set.Expression(table.Status, _Literal(JobStatus.Idle))
            .Expression(table.ScheduledAt, at)
            .Expression(table.RetryCount, "0")
            .Null(table.ExecutedAt)
            .Null(table.AttemptStartedAt)
            .Null(table.ExceptionMessage)
            .Null(table.FailureFingerprint)
            .EndLease(table, RowLeaseState.Revoked)
            .Expression(table.UpdatedAt, at);

        await using var update = session.Command(
            $"""
            UPDATE {table.Sql}
            SET {set.Assignments()}
            WHERE {table.WorkflowId} = @workflowId AND {table.Function} = '{JobContract.WorkflowCompletionFunction}'
            """
        );
        set.Bind(update);
        await update.Guid("workflowId", workflowId).ExecuteAsync(cancellationToken).ConfigureAwait(false);
    }

    #endregion

    #region Repair

    // The checks every repair shares, under the instance lock. A repair that refuses is rolled back.
    private Task<WorkflowRepairResult> _RepairWorkflowAsync(
        string operation,
        Guid workflowId,
        JobWorkflowRepair repair,
        string? callerTenantId,
        bool rejectCrossTenant,
        Func<JobsSession, RepairContext, CancellationToken, Task<WorkflowRepairResult>> apply,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(repair);
        repair.Validate();

        return _WorkflowWriteAsync(
            operation,
            async (session, ct) =>
            {
                var context = await _ReadRepairContextAsync(
                        session,
                        workflowId,
                        repair,
                        callerTenantId,
                        rejectCrossTenant,
                        ct
                    )
                    .ConfigureAwait(false);
                var result = context is null
                    ? WorkflowRepairResult.Refused
                    : await apply(session, context, ct).ConfigureAwait(false);

                return new WriteVerdict<WorkflowRepairResult>(result.Accepted, result);
            },
            cancellationToken
        );
    }

    private async Task<RepairContext?> _ReadRepairContextAsync(
        JobsSession session,
        Guid workflowId,
        JobWorkflowRepair repair,
        string? callerTenantId,
        bool rejectCrossTenant,
        CancellationToken cancellationToken
    )
    {
        var instance = await session.LockInstanceAsync(workflowId, cancellationToken).ConfigureAwait(false);

        if (
            instance is not { Status: JobWorkflowStatus.CompensationFailed }
            || instance.Revision != repair.ExpectedRevision
            || !JobContract.IsWorkflowTenantAllowed(instance.TenantId, callerTenantId, rejectCrossTenant)
        )
        {
            return null;
        }

        var now = await _StoreNowAsync(session, cancellationToken).ConfigureAwait(false);
        var table = Tables.TimeJobs;
        List<UndoRow> undoRows;

        await using (
            var command = session.Command(
                $"SELECT {table.Id}, {table.Function}, {table.Status}, {table.FailureFingerprint}, "
                    + $"{table.LeaseState}, {table.LeaseExpiresAt} FROM {table.Sql} "
                    + $"WHERE {table.WorkflowId} = @workflowId AND {table.CompensationForStepId} IS NOT NULL"
            )
        )
        {
            undoRows = await command
                .Guid("workflowId", workflowId)
                .ReadAsync(
                    static reader =>
                    {
                        var row = new JobsRowReader(reader);

                        return new UndoRow(
                            Id: row.Guid(),
                            Function: row.String(),
                            Status: row.Enum<JobStatus>(),
                            FailureFingerprint: row.NullableString(),
                            LeaseState: (RowLeaseState)row.Int16(),
                            LeaseExpiresAt: row.NullableInstant()
                        );
                    },
                    cancellationToken
                )
                .ConfigureAwait(false);
        }

        // A repair waits until no undo job can still write.
        if (
            undoRows.Exists(row =>
                !ChainRunConditionRules.IsTerminal(row.Status)
                || (row.LeaseState == RowLeaseState.Active && row.LeaseExpiresAt > now)
            )
        )
        {
            return null;
        }

        var descriptors = await _ReadWorkflowDescriptorsAsync(session, workflowId, cancellationToken)
            .ConfigureAwait(false);
        var undoById = undoRows.ToDictionary(static row => row.Id);
        var failed = new List<UndoRow>();

        foreach (var descriptor in descriptors)
        {
            if (
                descriptor.State == JobCompensationDescriptorState.Scheduled
                && descriptor.UndoJobId is { } undoId
                && undoById.TryGetValue(undoId, out var undo)
                && undo.Status is not (JobStatus.Succeeded or JobStatus.DueDone)
            )
            {
                failed.Add(undo);
            }
        }

        return new RepairContext(instance, now, descriptors, failed);
    }

    private async Task<WorkflowRepairResult> _ResumeCompensationAsync(
        JobsSession session,
        RepairContext context,
        JobWorkflowRepair repair,
        CancellationToken cancellationToken
    )
    {
        var (instance, now, _, failed) = context;

        if (failed.Count == 0)
        {
            return WorkflowRepairResult.Refused;
        }

        var ordered = failed.OrderBy(static undo => undo.Id).ToList();
        var table = Tables.TimeJobs;

        foreach (var chunk in ordered.Select(static undo => undo.Id).Chunk(_IdChunkSize))
        {
            var set = JobsRowSet.For(Tables, table);
            var at = set.Parameter((command, name) => command.Instant(name, now));
            set.Expression(table.Status, _Literal(JobStatus.Idle))
                .Expression(table.RetryCount, "0")
                .Null(table.ExceptionMessage)
                .Null(table.FailureFingerprint)
                .Null(table.SkippedReason)
                .Null(table.ExecutedAt)
                .Null(table.AttemptStartedAt)
                .Expression(table.CancelRequested, Tables.False)
                .Null(table.CancelRequestedAt)
                .Null(table.IncompatibleBackoffUntil)
                .EndLease(table, RowLeaseState.Revoked)
                .Expression(table.ScheduledAt, at)
                .Expression(table.EligibleAt, at)
                .Expression(table.UpdatedAt, at);

            await using var update = session.Command(
                $"UPDATE {table.Sql} SET {set.Assignments()} WHERE {set.InIds(table.Id, chunk)}"
            );
            set.Bind(update);
            await update.ExecuteAsync(cancellationToken).ConfigureAwait(false);
        }

        var diagnostics =
            "Archived failures: "
            + string.Join(
                "; ",
                ordered.Select(static undo =>
                    $"{undo.Id:D} ({undo.Function}): {undo.FailureFingerprint ?? undo.Status.ToString()}"
                )
            );

        if (
            !await _ApplyRepairTransitionAsync(
                    session,
                    instance,
                    repair,
                    JobWorkflowStatus.Compensating,
                    JobWorkflowEventKind.CompensationResumed,
                    targetJobId: null,
                    diagnostics,
                    now,
                    cancellationToken
                )
                .ConfigureAwait(false)
        )
        {
            return WorkflowRepairResult.Refused;
        }

        await _RearmCompletionRowAsync(session, instance.Id, now, cancellationToken).ConfigureAwait(false);

        return new WorkflowRepairResult { Accepted = true, WakeScheduler = true };
    }

    private async Task<WorkflowRepairResult> _SkipCompensationAsync(
        JobsSession session,
        RepairContext context,
        Guid compensationJobId,
        JobWorkflowRepair repair,
        CancellationToken cancellationToken
    )
    {
        var (instance, now, descriptors, failed) = context;
        var target = descriptors.Find(descriptor =>
            descriptor.State == JobCompensationDescriptorState.Scheduled && descriptor.UndoJobId == compensationJobId
        );

        if (target is null || !failed.Exists(undo => undo.Id == compensationJobId))
        {
            return WorkflowRepairResult.Refused;
        }

        var table = Tables.CompensationDescriptors;

        await using (
            var update = session.Command(
                $"UPDATE {table.Sql} SET {table.State} = {_Literal(JobCompensationDescriptorState.Skipped)}, "
                    + $"{table.WaivedBy} = @actor, {table.WaivedReason} = @reason, {table.WaivedAt} = @now "
                    + $"WHERE {table.Id} = @id"
            )
        )
        {
            await update
                .Text("actor", repair.Actor)
                .Text("reason", repair.Reason)
                .Instant("now", now)
                .Guid("id", target.Id)
                .ExecuteAsync(cancellationToken)
                .ConfigureAwait(false);
        }

        // Rollback goes on only once every other failed undo job has been dealt with too.
        var last = !failed.Exists(undo => undo.Id != compensationJobId);

        if (
            !await _ApplyRepairTransitionAsync(
                    session,
                    instance,
                    repair,
                    last ? JobWorkflowStatus.Compensating : JobWorkflowStatus.CompensationFailed,
                    JobWorkflowEventKind.CompensationSkipped,
                    compensationJobId,
                    diagnostics: null,
                    now,
                    cancellationToken
                )
                .ConfigureAwait(false)
        )
        {
            return WorkflowRepairResult.Refused;
        }

        if (last)
        {
            await _RearmCompletionRowAsync(session, instance.Id, now, cancellationToken).ConfigureAwait(false);
        }

        return new WorkflowRepairResult { Accepted = true, WakeScheduler = last };
    }

    private async Task<WorkflowRepairResult> _ResolveCompensationAsync(
        JobsSession session,
        RepairContext context,
        JobWorkflowRepair repair,
        CancellationToken cancellationToken
    )
    {
        var (instance, now, descriptors, _) = context;
        await _SetDescriptorStateAsync(
                session,
                [
                    .. descriptors
                        .Where(static d =>
                            d.State
                                is JobCompensationDescriptorState.Pending
                                    or JobCompensationDescriptorState.Scheduled
                        )
                        .Select(static d => d.Id),
                ],
                JobCompensationDescriptorState.Resolved,
                cancellationToken
            )
            .ConfigureAwait(false);

        if (
            !await _ApplyRepairTransitionAsync(
                    session,
                    instance,
                    repair,
                    JobWorkflowStatus.Resolved,
                    JobWorkflowEventKind.WorkflowResolved,
                    targetJobId: null,
                    diagnostics: null,
                    now,
                    cancellationToken
                )
                .ConfigureAwait(false)
        )
        {
            return WorkflowRepairResult.Refused;
        }

        await _CloseCompletionRowAsync(session, instance.Id, now, cancellationToken).ConfigureAwait(false);

        return new WorkflowRepairResult
        {
            Accepted = true,
            FinalStatus = JobWorkflowStatus.Resolved,
            RootFunction = instance.RootFunction,
        };
    }

    // Moves a failed rollback into its next status and records who decided it.
    private static async Task<bool> _ApplyRepairTransitionAsync(
        JobsSession session,
        LockedWorkflowInstance instance,
        JobWorkflowRepair repair,
        JobWorkflowStatus status,
        JobWorkflowEventKind kind,
        Guid? targetJobId,
        string? diagnostics,
        DateTimeOffset now,
        CancellationToken cancellationToken
    )
    {
        var revision = instance.Revision + 1;

        if (
            !await session
                .UpdateInstanceStateAsync(
                    instance.Id,
                    JobWorkflowStatus.CompensationFailed,
                    status,
                    instance.EndReason,
                    instance.CurrentCompensationRound,
                    revision,
                    finalize: status.IsFinal(),
                    now,
                    cancellationToken
                )
                .ConfigureAwait(false)
        )
        {
            return false;
        }

        await session
            .AppendEventAsync(
                new JobWorkflowEventEntity
                {
                    WorkflowId = instance.Id,
                    Revision = revision,
                    Kind = kind,
                    Status = status,
                    EndReason = instance.EndReason,
                    CompensationRound = instance.CurrentCompensationRound,
                    TargetJobId = targetJobId,
                    Actor = repair.Actor,
                    Reason = repair.Reason,
                    Diagnostics = diagnostics,
                    OccurredAt = now,
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        return true;
    }

    #endregion

    private sealed record WorkflowDrain(Guid WorkflowId, JobWorkflowEndReason Reason, int RetryAttempt)
    {
        public string? CallerTenantId { get; init; }

        public bool RejectCrossTenant { get; init; }

        public LockedWorkflowInstance? LockedInstance { get; init; }

        public FencedRow<Guid>? CompletionRow { get; init; }

        public List<UnfinishedMember>? LockedMembers { get; init; }
    }

    private sealed record UndoRow(
        Guid Id,
        string Function,
        JobStatus Status,
        string? FailureFingerprint,
        RowLeaseState LeaseState,
        DateTimeOffset? LeaseExpiresAt
    );

    private sealed record RepairContext(
        LockedWorkflowInstance Instance,
        DateTimeOffset Now,
        List<JobCompensationDescriptorEntity> Descriptors,
        List<UndoRow> Failed
    );
}
