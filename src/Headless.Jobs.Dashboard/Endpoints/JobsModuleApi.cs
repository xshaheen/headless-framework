// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using Headless.Checks;
using Headless.Dashboard;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;

namespace Headless.Jobs;

/// <summary>
/// The Jobs module's own read API at <c>{base}/api/jobs</c>: runs, attempts, cron jobs with their next fires and last
/// run, a draft schedule preview, functions, nodes, and runs per day. <see cref="JobsCreateEndpoints"/> maps the
/// create calls.
/// </summary>
internal sealed class JobsModuleApi(
    IJobsDashboardReader reader,
    IJobsDashboardWriter writer,
    IJobsHostScheduler scheduler,
    JobsChangePublisher publisher,
    JobsDashboardEventNotifier notifier,
    TimeProvider timeProvider,
    JobsForwarding? forwarding = null
)
{
    /// <summary>The most runs one list call returns.</summary>
    internal const int MaxListLimit = 200;

    /// <summary>The most next fires one preview returns.</summary>
    internal const int MaxFires = 50;

    /// <summary>The most days one series covers.</summary>
    internal const int MaxSeriesDays = 92;

    private static readonly JobsRunListQueryValidator _RunListValidator = new();
    private static readonly JobsRunSearchBodyValidator _RunSearchValidator = new();
    private static readonly DateOnly _FirstSeriesDay = DateOnly.MinValue.AddDays(1);
    private static readonly DateOnly _LastSeriesDay = DateOnly.MaxValue.AddDays(-1);

    private const int _DefaultListLimit = 50;
    private const int _DefaultFires = 5;

    private readonly IJobsDashboardReader _reader = Argument.IsNotNull(reader);
    private readonly IJobsDashboardWriter _writer = Argument.IsNotNull(writer);
    private readonly IJobsHostScheduler _scheduler = Argument.IsNotNull(scheduler);
    private readonly JobsChangePublisher _publisher = Argument.IsNotNull(publisher);
    private readonly TimeProvider _timeProvider = Argument.IsNotNull(timeProvider);
    private readonly JobsDashboardEventNotifier _notifier = Argument.IsNotNull(notifier);
    private readonly JobsForwarding? _forwarding = forwarding;

    public void Map(DashboardModuleEndpoints endpoints)
    {
        var routes = endpoints.Routes;

        routes.MapGet("/runs", _ListRunsAsync);
        // A search reads and changes nothing; it is a POST so the correlation id stays out of URLs and request logs.
        routes.MapPost("/runs/search", _SearchRunsAsync);
        routes.MapGet("/runs/{runId}", _GetRunAsync);
        routes.MapGet("/runs/{runId}/attempts", _GetAttemptsAsync);
        routes.MapGet("/cron-jobs", _ListCronJobsAsync);
        routes.MapGet("/cron-jobs/{cronJobId}", _GetCronJobAsync);
        routes.MapGet("/cron-preview", _Preview);
        routes.MapGet("/functions", _ListFunctionsAsync);
        routes.MapGet("/nodes", _ListNodesAsync);
        routes.MapGet("/signals/unmatched", _ListUnmatchedSignalsAsync);
        routes.MapGet("/workflows", _ListWorkflowsAsync);
        routes.MapGet("/workflows/{workflowId}", _GetWorkflowAsync);
        routes.MapGet("/workflows/{workflowId}/compensations", _ListWorkflowCompensationsAsync);
        routes.MapGet("/workflows/{workflowId}/events", _ListWorkflowEventsAsync);
        endpoints.RequireOperate(
            routes.MapPost("/workflows/{workflowId}/resume-compensation", _ResumeCompensationAsync)
        );
        endpoints.RequireOperate(
            routes.MapPost("/workflows/{workflowId}/compensations/{compensationJobId}/skip", _SkipCompensationAsync)
        );
        endpoints.RequireOperate(routes.MapPost("/workflows/{workflowId}/resolve", _ResolveWorkflowAsync));
        routes.MapGet("/series/daily", _DailySeriesAsync);
        JobsPeerEndpoints.Map(routes, _scheduler);
    }

    private Task<Results<JsonHttpResult<JobsRunList>, ValidationProblem>> _ListRunsAsync(
        [AsParameters] JobsRunListQuery request,
        CancellationToken cancellationToken
    )
    {
        return _ReadRunsAsync(request, correlationId: null, cancellationToken);
    }

    private async Task<Results<JsonHttpResult<JobsRunList>, ValidationProblem>> _SearchRunsAsync(
        HttpContext context,
        CancellationToken cancellationToken
    )
    {
        JobsRunSearchBody? body;

        try
        {
            body = await JsonSerializer
                .DeserializeAsync(
                    context.Request.Body,
                    JobsDashboardJsonContext.Default.JobsRunSearchBody,
                    cancellationToken
                )
                .ConfigureAwait(false);
        }
        catch (JsonException)
        {
            body = null;
        }

        // The problems name the fields, never the id searched for: a problem is served, and a host may log it.
        if (body is null)
        {
            return DashboardValidation.Problem(
                DashboardValidation.BodyField,
                DashboardValidation.JsonRule,
                "The body must be a search: { correlationId, and the list's filters }."
            );
        }

        if (
            await _RunSearchValidator.ValidateAsync(body, cancellationToken).ConfigureAwait(false) is
            { IsValid: false } invalid
        )
        {
            return DashboardValidation.Problem(invalid);
        }

        return await _ReadRunsAsync(body.ToListQuery(), body.CorrelationId, cancellationToken).ConfigureAwait(false);
    }

    private async Task<Results<JsonHttpResult<JobsRunList>, ValidationProblem>> _ReadRunsAsync(
        JobsRunListQuery request,
        string? correlationId,
        CancellationToken cancellationToken
    )
    {
        if (
            await _RunListValidator.ValidateAsync(request, cancellationToken).ConfigureAwait(false) is
            { IsValid: false } invalid
        )
        {
            return DashboardValidation.Problem(invalid);
        }

        var query = new JobsRunScope
        {
            Kind = request.ReadKind(),
            Functions = request.Function,
            Statuses = request.ReadStatuses(),
            CronJobId = request.CronJobId,
            CorrelationId = correlationId,
            Fingerprint = request.Fingerprint,
            From = request.From,
            Before = request.Before,
            ActionableOnly = request.Actionable == true,
            Search = request.Search,
        }.ToQuery() with
        {
            SortBy = request.ReadSort(),
            SortDirection = request.ReadDirection(),
        };
        var cursor = request.ReadCursor();

        if (cursor?.Fits(query) == false)
        {
            return DashboardValidation.Problem(
                "after",
                DashboardValidation.InvalidRule,
                "after was read with another sort, direction, filter, or search; read the first page again."
            );
        }

        var take = Math.Clamp(request.Limit ?? _DefaultListLimit, 1, MaxListLimit);
        var page = await _reader.ListRunsAsync(query, cursor, take, cancellationToken).ConfigureAwait(false);
        // The list keeps the count its first page read, so a later page skips the count's second store read.
        JobRunCount? count = cursor is null
            ? await _reader.CountRunsAsync(query, cancellationToken).ConfigureAwait(false)
            : null;

        return TypedResults.Json(
            new JobsRunList(
                [.. page.Runs.Select(JobsRunView.From)],
                count?.Count,
                count?.Capped,
                page.Next?.ToString()
            ),
            JobsDashboardJsonContext.Default.JobsRunList
        );
    }

    private async Task<Results<JsonHttpResult<JobsRunDetail>, NotFound>> _GetRunAsync(
        string runId,
        CancellationToken cancellationToken
    )
    {
        if (
            !Guid.TryParse(runId, out var id)
            || await _reader.GetRunAsync(id, cancellationToken).ConfigureAwait(false) is not { } run
        )
        {
            return TypedResults.NotFound();
        }

        var children =
            run.Kind == JobRunKind.TimeJob
                ? await _reader.GetChildIdsAsync(run.Id, cancellationToken).ConfigureAwait(false)
                : [];

        // A join shows where each branch of its group stands, which its own status cannot say while it waits.
        IReadOnlyList<JobsJoinBranchView>? branches = null;
        if (run.JoinPolicy is not null)
        {
            var group = await _reader.GetJoinBranchesAsync(run.Id, cancellationToken).ConfigureAwait(false);
            branches =
            [
                .. group.Select(static branch => new JobsJoinBranchView(branch.Id, branch.Function, branch.Status)),
            ];
        }

        return TypedResults.Json(
            new JobsRunDetail(JobsRunView.From(run), children, branches),
            JobsDashboardJsonContext.Default.JobsRunDetail
        );
    }

    private async Task<Results<JsonHttpResult<JobsAttemptList>, NotFound>> _GetAttemptsAsync(
        string runId,
        CancellationToken cancellationToken
    )
    {
        if (
            !Guid.TryParse(runId, out var id)
            || await _reader.GetRunAsync(id, cancellationToken).ConfigureAwait(false) is not { } run
        )
        {
            return TypedResults.NotFound();
        }

        var attempts = await _reader.GetAttemptsAsync(run.Kind, run.Id, cancellationToken).ConfigureAwait(false);

        return TypedResults.Json(
            new JobsAttemptList([.. attempts.OrderBy(static a => a.Number).Select(JobsAttemptView.From)]),
            JobsDashboardJsonContext.Default.JobsAttemptList
        );
    }

    private async Task<Results<JsonHttpResult<JobsUnmatchedSignalList>, ValidationProblem>> _ListUnmatchedSignalsAsync(
        int? limit,
        string? after,
        CancellationToken cancellationToken
    )
    {
        JobUnmatchedSignalCursor? cursor = null;
        if (!string.IsNullOrEmpty(after))
        {
            if (!_TryDecodeUnmatchedCursor(after, out cursor))
            {
                return DashboardValidation.Problem(
                    "after",
                    DashboardValidation.InvalidRule,
                    "after is not a valid unmatched-signal cursor; read the first page again."
                );
            }
        }

        var take = Math.Clamp(limit ?? _DefaultListLimit, 1, MaxListLimit);
        var replies = await _reader
            .GetUnmatchedSignalRepliesAsync(take + 1, cursor, cancellationToken)
            .ConfigureAwait(false);

        string? nextCursor = null;
        IReadOnlyList<JobUnmatchedSignalReply> page = replies;
        if (replies.Count > take)
        {
            page = [.. replies.Take(take)];
            var last = page[^1];
            nextCursor = _EncodeUnmatchedCursor(
                new JobUnmatchedSignalCursor
                {
                    ReceivedAt = last.ReceivedAt,
                    ScopeKey = JobContract.CanonicalScopeKey(last.TenantId),
                    SignalName = last.SignalName,
                    Occurrence = last.Occurrence,
                }
            );
        }

        return TypedResults.Json(
            new JobsUnmatchedSignalList(
                [.. page.Select(JobsUnmatchedSignalView.From)],
                nextCursor,
                _timeProvider.GetUtcNow()
            ),
            JobsDashboardJsonContext.Default.JobsUnmatchedSignalList
        );
    }

    private async Task<Results<JsonHttpResult<JobsWorkflowList>, ValidationProblem>> _ListWorkflowsAsync(
        string? status,
        int? limit,
        string? after,
        CancellationToken cancellationToken
    )
    {
        JobWorkflowStatus? parsedStatus = null;
        if (!string.IsNullOrWhiteSpace(status))
        {
            if (!Enum.TryParse<JobWorkflowStatus>(status, ignoreCase: true, out var s) || !Enum.IsDefined(s))
            {
                return DashboardValidation.Problem(
                    "status",
                    DashboardValidation.InvalidRule,
                    $"'{status}' is not a recognized workflow status."
                );
            }

            parsedStatus = s;
        }

        JobsWorkflowCursor? cursor = null;
        if (!string.IsNullOrEmpty(after))
        {
            if (!_TryDecodeWorkflowCursor(after, out cursor))
            {
                return DashboardValidation.Problem(
                    "after",
                    DashboardValidation.InvalidRule,
                    "after is not a valid workflow cursor; read the first page again."
                );
            }
        }

        var take = Math.Clamp(limit ?? _DefaultListLimit, 1, MaxListLimit);
        var items = await _reader
            .ListWorkflowsAsync(parsedStatus, take + 1, cursor?.CreatedAt, cursor?.Id, cancellationToken)
            .ConfigureAwait(false);

        string? nextCursor = null;
        IReadOnlyList<JobWorkflowListItem> page = items;
        if (items.Count > take)
        {
            page = [.. items.Take(take)];
            var last = page[^1];
            nextCursor = _EncodeWorkflowCursor(new JobsWorkflowCursor(last.CreatedAt, last.Id));
        }

        int? count = null;
        bool? countCapped = null;
        if (cursor is null && parsedStatus is { } statusFilter)
        {
            var counted = await _reader
                .CountWorkflowsByStatusAsync(statusFilter, JobRunCount.DefaultCap, cancellationToken)
                .ConfigureAwait(false);
            count = counted.Count;
            countCapped = counted.Capped;
        }

        return TypedResults.Json(
            new JobsWorkflowList(
                [.. page.Select(JobsWorkflowListItemView.From)],
                count,
                countCapped,
                nextCursor,
                _timeProvider.GetUtcNow()
            ),
            JobsDashboardJsonContext.Default.JobsWorkflowList
        );
    }

    private async Task<Results<JsonHttpResult<JobsWorkflowDetailView>, NotFound>> _GetWorkflowAsync(
        string workflowId,
        CancellationToken cancellationToken
    )
    {
        if (
            !Guid.TryParse(workflowId, out var id)
            || await _reader.GetWorkflowAsync(id, cancellationToken).ConfigureAwait(false) is not { } run
        )
        {
            return TypedResults.NotFound();
        }

        return TypedResults.Json(
            JobsWorkflowDetailView.From(run),
            JobsDashboardJsonContext.Default.JobsWorkflowDetailView
        );
    }

    private async Task<
        Results<JsonHttpResult<JobsWorkflowCompensationList>, NotFound, ValidationProblem>
    > _ListWorkflowCompensationsAsync(
        string workflowId,
        bool? failedOnly,
        int? limit,
        string? after,
        CancellationToken cancellationToken
    )
    {
        if (
            !Guid.TryParse(workflowId, out var id)
            || await _reader.GetWorkflowStatusAsync(id, cancellationToken).ConfigureAwait(false) is null
        )
        {
            return TypedResults.NotFound();
        }

        JobsWorkflowCompensationCursor? cursor = null;
        if (!string.IsNullOrEmpty(after))
        {
            if (!_TryDecodeCompensationCursor(after, out cursor))
            {
                return DashboardValidation.Problem(
                    "after",
                    DashboardValidation.InvalidRule,
                    "after is not a valid compensation cursor; read the first page again."
                );
            }
        }

        var take = Math.Clamp(limit ?? _DefaultListLimit, 1, MaxListLimit);
        var items = await _reader
            .GetWorkflowCompensationsAsync(
                id,
                failedOnly ?? false,
                take + 1,
                cursor?.StepId,
                cursor?.Ordinal,
                cancellationToken
            )
            .ConfigureAwait(false);

        string? nextCursor = null;
        IReadOnlyList<JobWorkflowCompensationItem> page = items;
        if (items.Count > take)
        {
            page = [.. items.Take(take)];
            var last = page[^1];
            nextCursor = _EncodeCompensationCursor(new JobsWorkflowCompensationCursor(last.StepId, last.Ordinal));
        }

        return TypedResults.Json(
            new JobsWorkflowCompensationList(
                [.. page.Select(JobsWorkflowCompensationView.From)],
                nextCursor,
                _timeProvider.GetUtcNow()
            ),
            JobsDashboardJsonContext.Default.JobsWorkflowCompensationList
        );
    }

    private async Task<
        Results<JsonHttpResult<JobsWorkflowEventList>, NotFound, ValidationProblem>
    > _ListWorkflowEventsAsync(string workflowId, long? afterRevision, int? limit, CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(workflowId, out var id))
        {
            return TypedResults.NotFound();
        }

        if (afterRevision is < 0)
        {
            return DashboardValidation.Problem(
                "afterRevision",
                DashboardValidation.InvalidRule,
                "afterRevision must be non-negative."
            );
        }

        var take = Math.Clamp(limit ?? _DefaultListLimit, 1, MaxListLimit);
        var events = await _reader
            .GetWorkflowEventsAsync(id, afterRevision, take + 1, cancellationToken)
            .ConfigureAwait(false);

        if (events is null)
        {
            return TypedResults.NotFound();
        }

        var hasMore = events.Count > take;
        IReadOnlyList<JobWorkflowEvent> page = hasMore ? [.. events.Take(take)] : events;
        long? nextAfterRevision = hasMore && page.Count > 0 ? page[^1].Revision : null;

        return TypedResults.Json(
            new JobsWorkflowEventList(
                [.. page.Select(JobsWorkflowEventView.From)],
                nextAfterRevision,
                hasMore,
                _timeProvider.GetUtcNow()
            ),
            JobsDashboardJsonContext.Default.JobsWorkflowEventList
        );
    }

    private Task<
        Results<JsonHttpResult<JobsWorkflowRepairResponse>, NotFound, ValidationProblem, ProblemHttpResult>
    > _ResumeCompensationAsync(string workflowId, HttpContext context, CancellationToken cancellationToken) =>
        _HandleWorkflowRepairAsync(
            workflowId,
            context,
            (id, repair, ct) => _writer.ResumeWorkflowCompensationAsync(id, repair, ct),
            cancellationToken
        );

    private async Task<
        Results<JsonHttpResult<JobsWorkflowRepairResponse>, NotFound, ValidationProblem, ProblemHttpResult>
    > _SkipCompensationAsync(
        string workflowId,
        string compensationJobId,
        HttpContext context,
        CancellationToken cancellationToken
    )
    {
        if (!Guid.TryParse(compensationJobId, out var undoId))
        {
            return TypedResults.NotFound();
        }

        return await _HandleWorkflowRepairAsync(
                workflowId,
                context,
                (id, repair, ct) => _writer.SkipWorkflowCompensationAsync(id, undoId, repair, ct),
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    private Task<
        Results<JsonHttpResult<JobsWorkflowRepairResponse>, NotFound, ValidationProblem, ProblemHttpResult>
    > _ResolveWorkflowAsync(string workflowId, HttpContext context, CancellationToken cancellationToken) =>
        _HandleWorkflowRepairAsync(
            workflowId,
            context,
            (id, repair, ct) => _writer.ResolveWorkflowAsync(id, repair, ct),
            cancellationToken
        );

    private async Task<
        Results<JsonHttpResult<JobsWorkflowRepairResponse>, NotFound, ValidationProblem, ProblemHttpResult>
    > _HandleWorkflowRepairAsync(
        string workflowId,
        HttpContext context,
        Func<Guid, JobWorkflowRepair, CancellationToken, Task<bool>> execute,
        CancellationToken cancellationToken
    )
    {
        if (!Guid.TryParse(workflowId, out var id))
        {
            return TypedResults.NotFound();
        }

        JobsWorkflowRepairBody? body;
        try
        {
            body = await JsonSerializer
                .DeserializeAsync(
                    context.Request.Body,
                    JobsDashboardJsonContext.Default.JobsWorkflowRepairBody,
                    cancellationToken
                )
                .ConfigureAwait(false);
        }
        catch (JsonException)
        {
            body = null;
        }

        if (body is null)
        {
            return DashboardValidation.Problem(
                DashboardValidation.BodyField,
                DashboardValidation.JsonRule,
                "The body must be a JSON object with expectedRevision and reason."
            );
        }

        if (body.ExpectedRevision <= 0)
        {
            return DashboardValidation.Problem(
                "expectedRevision",
                DashboardValidation.InvalidRule,
                "expectedRevision must be a positive integer."
            );
        }

        var trimmedReason = body.Reason?.Trim() ?? string.Empty;
        if (trimmedReason.Length is 0 or > JobWorkflowRepair.ReasonMaxLength)
        {
            return DashboardValidation.Problem(
                "reason",
                DashboardValidation.InvalidRule,
                $"reason is required and must be at most {JobWorkflowRepair.ReasonMaxLength} characters."
            );
        }

        if (!_TryResolveSignedInActor(context, out var actor, out var validationError, out var problemError))
        {
            return validationError is not null ? validationError : problemError!;
        }

        JobWorkflowRepair repair;
        try
        {
            repair = new JobWorkflowRepair
            {
                ExpectedRevision = body.ExpectedRevision,
                Actor = actor,
                Reason = trimmedReason,
            };
            repair.Validate();
        }
        catch (ArgumentException ex)
        {
            return DashboardValidation.Problem("reason", DashboardValidation.InvalidRule, ex.Message);
        }

        var existing = await _reader.GetWorkflowAsync(id, cancellationToken).ConfigureAwait(false);
        if (existing is null)
        {
            return TypedResults.NotFound();
        }

        var accepted = await execute(id, repair, cancellationToken).ConfigureAwait(false);
        var current = await _reader.GetWorkflowAsync(id, cancellationToken).ConfigureAwait(false);
        var view = current is null ? null : JobsWorkflowDetailView.From(current);

        if (!accepted)
        {
            return TypedResults.Json(
                new JobsWorkflowRepairResponse(Accepted: false, view),
                JobsDashboardJsonContext.Default.JobsWorkflowRepairResponse,
                statusCode: StatusCodes.Status409Conflict
            );
        }

        if (current is not null)
        {
            _publisher.PublishWorkflowChanged(id, current.Revision);
        }

        return TypedResults.Json(
            new JobsWorkflowRepairResponse(Accepted: true, view),
            JobsDashboardJsonContext.Default.JobsWorkflowRepairResponse
        );
    }

    private static bool _TryResolveSignedInActor(
        HttpContext context,
        out string actor,
        out ValidationProblem? validationFailure,
        out ProblemHttpResult? problemFailure
    )
    {
        actor = string.Empty;
        validationFailure = null;
        problemFailure = null;

        var user = context.User;
        if (user.Identity is not { IsAuthenticated: true } identity)
        {
            problemFailure = TypedResults.Problem(
                statusCode: StatusCodes.Status401Unauthorized,
                title: "Operator identity required",
                detail: "Workflow repair requires an authenticated operator identity."
            );
            return false;
        }

        var candidate = !string.IsNullOrWhiteSpace(identity.Name)
            ? identity.Name
            : user.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value ?? user.FindFirst("sub")?.Value;

        var trimmed = candidate?.Trim();
        if (
            string.IsNullOrWhiteSpace(trimmed)
            || string.Equals(trimmed, "anonymous", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "host-user", StringComparison.OrdinalIgnoreCase)
        )
        {
            problemFailure = TypedResults.Problem(
                statusCode: StatusCodes.Status403Forbidden,
                title: "Named operator identity required",
                detail: "Workflow repair cannot run under an unidentified or placeholder principal."
            );
            return false;
        }

        if (trimmed.Length > JobWorkflowRepair.ActorMaxLength)
        {
            validationFailure = DashboardValidation.Problem(
                "actor",
                DashboardValidation.InvalidRule,
                $"Signed-in operator identity exceeds {JobWorkflowRepair.ActorMaxLength} characters."
            );
            return false;
        }

        actor = trimmed;
        return true;
    }

    private static string _EncodeWorkflowCursor(JobsWorkflowCursor cursor)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(cursor, JobsDashboardJsonContext.Default.JobsWorkflowCursor);
        return System.Buffers.Text.Base64Url.EncodeToString(bytes);
    }

    private static bool _TryDecodeWorkflowCursor(string token, out JobsWorkflowCursor? cursor)
    {
        cursor = null;
        try
        {
            var bytes = System.Buffers.Text.Base64Url.DecodeFromChars(token);
            var parsed = JsonSerializer.Deserialize(bytes, JobsDashboardJsonContext.Default.JobsWorkflowCursor);
            if (parsed is null || parsed.Id == Guid.Empty)
            {
                return false;
            }

            cursor = parsed;
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string _EncodeCompensationCursor(JobsWorkflowCompensationCursor cursor)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(
            cursor,
            JobsDashboardJsonContext.Default.JobsWorkflowCompensationCursor
        );
        return System.Buffers.Text.Base64Url.EncodeToString(bytes);
    }

    private static bool _TryDecodeCompensationCursor(string token, out JobsWorkflowCompensationCursor? cursor)
    {
        cursor = null;
        try
        {
            var bytes = System.Buffers.Text.Base64Url.DecodeFromChars(token);
            var parsed = JsonSerializer.Deserialize(
                bytes,
                JobsDashboardJsonContext.Default.JobsWorkflowCompensationCursor
            );
            if (parsed is null || parsed.StepId == Guid.Empty || parsed.Ordinal < 0)
            {
                return false;
            }

            cursor = parsed;
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string _EncodeUnmatchedCursor(JobUnmatchedSignalCursor cursor)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(
            cursor,
            JobsDashboardJsonContext.Default.JobUnmatchedSignalCursor
        );
        return System.Buffers.Text.Base64Url.EncodeToString(bytes);
    }

    private static bool _TryDecodeUnmatchedCursor(string token, out JobUnmatchedSignalCursor? cursor)
    {
        cursor = null;
        try
        {
            var bytes = System.Buffers.Text.Base64Url.DecodeFromChars(token);
            var parsed = JsonSerializer.Deserialize(bytes, JobsDashboardJsonContext.Default.JobUnmatchedSignalCursor);
            if (
                parsed is null
                || string.IsNullOrEmpty(parsed.ScopeKey)
                || string.IsNullOrEmpty(parsed.SignalName)
                || string.IsNullOrEmpty(parsed.Occurrence)
            )
            {
                return false;
            }

            cursor = parsed;
            return true;
        }
        catch (Exception ex) when (ex is FormatException or JsonException)
        {
            return false;
        }
    }

    private async Task<JsonHttpResult<JobsCronJobList>> _ListCronJobsAsync(
        string? function,
        int? fires,
        CancellationToken cancellationToken
    )
    {
        // Computing next fires costs a cron parse per job, so a list caller gets them only when it asks for them.
        var count = fires is null ? 1 : Math.Clamp(fires.Value, 1, MaxFires);
        var cronJobs = await _reader.GetCronJobsAsync(cancellationToken).ConfigureAwait(false);
        // One read for every row's last run, never one per cron job.
        var lastRuns = await _reader.GetCronJobLastRunsAsync(cancellationToken).ConfigureAwait(false);
        var now = _Now();

        return TypedResults.Json(
            new JobsCronJobList([
                .. cronJobs
                    .Where(cronJob =>
                        function is null || string.Equals(cronJob.Function, function, StringComparison.Ordinal)
                    )
                    .OrderBy(static cronJob => cronJob.Function, StringComparer.Ordinal)
                    .ThenBy(static cronJob => cronJob.Id)
                    .Select(cronJob =>
                    {
                        var preview = _reader.Preview(cronJob.Expression, cronJob.TimeZoneId, now, count);

                        return JobsCronJobView.From(
                            cronJob,
                            preview,
                            fires is null || cronJob.IsPaused ? [] : preview.NextFiresUtc,
                            lastRuns.GetValueOrDefault(cronJob.Id)
                        );
                    }),
            ]),
            JobsDashboardJsonContext.Default.JobsCronJobList
        );
    }

    private async Task<Results<JsonHttpResult<JobsCronJobView>, NotFound>> _GetCronJobAsync(
        string cronJobId,
        int? fires,
        CancellationToken cancellationToken
    )
    {
        if (
            !Guid.TryParse(cronJobId, out var id)
            || await _reader.GetCronJobAsync(id, cancellationToken).ConfigureAwait(false) is not { } cronJob
        )
        {
            return TypedResults.NotFound();
        }

        // A paused cron job fires nothing until it is resumed, so it lists no next fires.
        var preview = _reader.Preview(
            cronJob.Expression,
            cronJob.TimeZoneId,
            _Now(),
            Math.Clamp(fires ?? _DefaultFires, 1, MaxFires)
        );

        var lastRuns = await _reader.GetCronJobLastRunsAsync(cancellationToken).ConfigureAwait(false);

        return TypedResults.Json(
            JobsCronJobView.From(
                cronJob,
                preview,
                cronJob.IsPaused ? [] : preview.NextFiresUtc,
                lastRuns.GetValueOrDefault(cronJob.Id)
            ),
            JobsDashboardJsonContext.Default.JobsCronJobView
        );
    }

    private Results<JsonHttpResult<JobsSchedulePreview>, ValidationProblem> _Preview(
        string? expression,
        string? timeZoneId,
        int? count
    )
    {
        if (string.IsNullOrWhiteSpace(expression))
        {
            return DashboardValidation.Problem(
                "expression",
                DashboardValidation.RequiredRule,
                "expression is required."
            );
        }

        var zone = string.IsNullOrWhiteSpace(timeZoneId) ? null : timeZoneId;
        var preview = _reader.Preview(expression, zone, _Now(), Math.Clamp(count ?? _DefaultFires, 1, MaxFires));

        return TypedResults.Json(
            new JobsSchedulePreview(
                zone ?? _reader.SchedulerTimeZone.Id,
                preview.Reading,
                preview.NextFiresUtc,
                preview.ValidationMessage
            ),
            JobsDashboardJsonContext.Default.JobsSchedulePreview
        );
    }

    private async Task<JsonHttpResult<JobsFunctionList>> _ListFunctionsAsync(CancellationToken cancellationToken)
    {
        var since = _timeProvider.GetUtcNow() - JobOverviewFigures.Window;
        var stats = (await _reader.GetFunctionStatsAsync(since, cancellationToken).ConfigureAwait(false)).ToDictionary(
            static row => row.Function,
            StringComparer.Ordinal
        );
        var nodes = await _reader.GetNodesAsync(cancellationToken).ConfigureAwait(false);
        var cronJobs = await _reader.GetCronJobsAsync(cancellationToken).ConfigureAwait(false);

        return TypedResults.Json(
            new JobsFunctionList([
                .. _reader.Functions.Select(function =>
                {
                    var row = stats.GetValueOrDefault(function.Name);

                    return new JobsFunctionView(
                        function.Name,
                        function.ContractVersion,
                        function.Priority,
                        function.MaxConcurrency,
                        function.RequestType,
                        function.CronExpression,
                        [
                            .. nodes
                                .Where(node => node.ClaimedFunctions?.Contains(function.Name) == true)
                                .Select(static node => node.Identity),
                        ],
                        row?.Succeeded ?? 0,
                        row?.Failed ?? 0,
                        row?.Running ?? 0,
                        row?.Waiting ?? 0,
                        row?.LastExecutedAt,
                        [
                            .. cronJobs
                                .Where(cronJob =>
                                    string.Equals(cronJob.Function, function.Name, StringComparison.Ordinal)
                                )
                                .Select(static cronJob => cronJob.Id),
                        ]
                    );
                }),
            ]),
            JobsDashboardJsonContext.Default.JobsFunctionList
        );
    }

    private async Task<JsonHttpResult<JobsNodeList>> _ListNodesAsync(
        HttpContext context,
        CancellationToken cancellationToken
    )
    {
        var nodes = await _reader.GetNodesAsync(cancellationToken).ConfigureAwait(false);
        var running = await _reader.CountRunningByOwnerAsync(cancellationToken).ConfigureAwait(false);
        var hostException = _notifier.LastHostException;
        var localNodeId = _LocalNodeId(nodes);

        var items = await Task.WhenAll(
                nodes.Select(async node =>
                {
                    var count = running.GetValueOrDefault(node.Owner);
                    // Only this host's exception is known here; a peer keeps its own in its own process.
                    var exception = node.IsLocal ? hostException : null;
                    var (schedulerState, schedulerStateReason) = await _GetSchedulerStateAsync(
                            node,
                            localNodeId,
                            context.User,
                            cancellationToken
                        )
                        .ConfigureAwait(false);

                    return new JobsNodeView(
                        node.Identity,
                        node.State,
                        node.Role,
                        node.ClaimedFunctions,
                        node.IsLocal,
                        node.MaxConcurrency,
                        count.Count,
                        count.Capped,
                        node.LastHeartbeatAt,
                        exception?.Message,
                        exception?.At,
                        schedulerState,
                        schedulerStateReason
                    );
                })
            )
            .ConfigureAwait(false);

        return TypedResults.Json(new JobsNodeList(items), JobsDashboardJsonContext.Default.JobsNodeList);
    }

    private Task<(string State, string? Reason)> _GetSchedulerStateAsync(
        JobsDashboardNode node,
        string localNodeId,
        System.Security.Claims.ClaimsPrincipal? user,
        CancellationToken cancellationToken
    )
    {
        if (node.IsLocal)
        {
            return Task.FromResult(JobsForwarding.LocalState(_scheduler));
        }

        if (_forwarding is null)
        {
            return Task.FromResult<(string, string?)>(
                (JobsForwarding.UnknownState, JobsForwarding.ForwardingDisabledReason)
            );
        }

        return _forwarding.GetPeerSchedulerStateAsync(node.Identity, localNodeId, user, cancellationToken);
    }

    private static string _LocalNodeId(IReadOnlyList<JobsDashboardNode> nodes)
    {
        var local = nodes.FirstOrDefault(static node => node.IsLocal);

        return local is not null ? JobsForwarding.NodeIdOf(local.Identity) : string.Empty;
    }

    private DateTime _Now() => _timeProvider.GetUtcNow().UtcDateTime;

    private async Task<Results<JsonHttpResult<JobsDailySeries>, ValidationProblem>> _DailySeriesAsync(
        string? kind,
        Guid? cronJobId,
        DateOnly? from,
        DateOnly? to,
        string? zone,
        CancellationToken cancellationToken
    )
    {
        if (!JobsRequestRules.IsEnumOrEmpty<JobRunKind>(kind))
        {
            return DashboardValidation.Problem(
                "kind",
                DashboardValidation.EnumRule,
                "kind must be TimeJob or CronJobOccurrence."
            );
        }

        if (from is not { } first || to is not { } last)
        {
            return DashboardValidation.Problem(
                from is null ? "from" : "to",
                DashboardValidation.RequiredRule,
                "from and to are required local dates (yyyy-MM-dd)."
            );
        }

        if (last < first)
        {
            return DashboardValidation.Problem("to", DashboardValidation.MinimumRule, "to must not be before from.");
        }

        // The edges run from the first day's midnight to the day after the last, converted to UTC, so a day at either
        // end of the calendar has no edge to stand on.
        if (first < _FirstSeriesDay || last > _LastSeriesDay)
        {
            return DashboardValidation.Problem(
                first < _FirstSeriesDay ? "from" : "to",
                first < _FirstSeriesDay ? DashboardValidation.MinimumRule : DashboardValidation.MaximumRule,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"from and to must be between {_FirstSeriesDay:yyyy-MM-dd} and {_LastSeriesDay:yyyy-MM-dd}."
                )
            );
        }

        if (last.DayNumber - first.DayNumber + 1 > MaxSeriesDays)
        {
            return DashboardValidation.Problem(
                "to",
                DashboardValidation.MaximumRule,
                $"A series covers at most {MaxSeriesDays} days."
            );
        }

        var timeZone = _reader.SchedulerTimeZone;

        if (!string.IsNullOrWhiteSpace(zone) && !TimeZoneInfo.TryFindSystemTimeZoneById(zone, out timeZone))
        {
            return DashboardValidation.Problem("zone", DashboardValidation.EnumRule, $"Unknown time zone '{zone}'.");
        }

        var days = Enumerable.Range(0, last.DayNumber - first.DayNumber + 1).Select(first.AddDays).ToArray();
        DateTime[] edges =
        [
            .. days.Select(day => _DayStartUtc(day, timeZone)),
            _DayStartUtc(last.AddDays(1), timeZone),
        ];
        var asOf = _timeProvider.GetUtcNow();
        var buckets = await _reader
            .CountRunsByBucketAsync(
                new JobRunQuery { Kind = DashboardValidation.ParseEnum<JobRunKind>(kind), CronJobId = cronJobId },
                edges,
                cancellationToken
            )
            .ConfigureAwait(false);
        var statuses = Enum.GetValues<JobStatus>();

        return TypedResults.Json(
            new JobsDailySeries(
                timeZone.Id,
                first,
                last,
                asOf,
                buckets.All(static bucket => bucket.Counts is not null),
                [
                    .. buckets.Select(
                        (bucket, index) =>
                            new JobsDailyBucket(
                                days[index],
                                bucket.Start,
                                bucket.End,
                                bucket.Counts is { } counts
                                    ? statuses.ToDictionary(
                                        static status => status.ToString(),
                                        status => counts.GetValueOrDefault(status),
                                        StringComparer.Ordinal
                                    )
                                    : null
                            )
                    ),
                ]
            ),
            JobsDashboardJsonContext.Default.JobsDailySeries
        );
    }

    /// <summary>
    /// The first instant of a local day: its midnight, or, where a daylight-saving gap skips midnight, the end of the
    /// gap, and the earlier instant where midnight repeats. So each day starts once and a short or long day keeps its
    /// true length.
    /// </summary>
    private static DateTime _DayStartUtc(DateOnly day, TimeZoneInfo zone)
    {
        var local = day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);

        // Gaps begin and end on whole minutes in the time-zone database, so the first valid minute is the gap's end.
        while (zone.IsInvalidTime(local))
        {
            local = local.AddMinutes(1);
        }

        if (zone.IsAmbiguousTime(local))
        {
            return DateTime.SpecifyKind(local - zone.GetAmbiguousTimeOffsets(local).Max(), DateTimeKind.Utc);
        }

        return DateTime.SpecifyKind(TimeZoneInfo.ConvertTimeToUtc(local, zone), DateTimeKind.Utc);
    }
}
