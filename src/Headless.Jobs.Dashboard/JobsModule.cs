// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Dashboard;
using Headless.Hosting;
using Microsoft.Extensions.Logging;

namespace Headless.Jobs;

/// <summary>
/// The Jobs dashboard module: runs, cron jobs, functions, and nodes of the host's Jobs store, with Needs you,
/// Overview figures and strip tracks, sidebar counts per run status, id lookup, related runs, traces, payloads, live changes
/// from every node, commands, and Operations.
/// </summary>
/// <remarks>
/// Its object kinds are <c>run</c> (a time job or a cron occurrence), <c>cron-job</c>, <c>function</c>, and
/// <c>node</c>, so its stream topics are <c>jobs.run</c> and <c>jobs.cron-job</c>. Its commands are
/// <c>jobs.requeue</c>, <c>jobs.cancel</c>, and <c>jobs.delete</c> on a run, which also run over a filter as
/// Operations, and <c>jobs.run-now</c>, <c>jobs.pause</c>, <c>jobs.resume</c>, and <c>jobs.edit-cron</c> on a cron job, and <c>jobs.delete-schedule-policy</c> on a
/// <c>schedule-policy</c>.
/// Its own API is mapped by <see cref="JobsModuleApi"/> (reads) and <see cref="JobsCreateEndpoints"/> (creates).
/// </remarks>
internal sealed class JobsModule
    : IDashboardModule,
        IDashboardAttentionSource,
        IDashboardOverviewSource,
        IDashboardCountSource,
        IDashboardObjectResolver,
        IDashboardRelatedSource,
        IDashboardTraceSource,
        IDashboardPayloadSource,
        IDashboardChangeSource,
        IDashboardCommandSource,
        IDashboardOperationRunner,
        IDashboardPeerAccess
{
    private readonly JobsSources _sources;
    private readonly JobsCounts _counts;
    private readonly JobsChangeSource _changes;
    private readonly JobsCommands _commands;
    private readonly JobsModuleApi _api;
    private readonly JobsCreateEndpoints _create;
    private readonly int _traceLimit;

    public JobsModule(
        IJobsDashboardReader reader,
        IJobsDashboardWriter writer,
        IJobsHostScheduler scheduler,
        JobsChangePublisher publisher,
        JobsDashboardEventNotifier notifier,
        TimeProvider timeProvider,
        JobsDashboardOptions options,
        JobsForwarding? forwarding = null,
        ILogger<JobsCommands>? commandsLogger = null,
        ILogTextMasker? textMasker = null
    )
    {
        Argument.IsNotNull(reader);
        Argument.IsNotNull(writer);
        Argument.IsNotNull(scheduler);
        Argument.IsNotNull(publisher);
        Argument.IsNotNull(notifier);
        Argument.IsNotNull(timeProvider);
        Argument.IsNotNull(options);

        _sources = new JobsSources(Id, reader, timeProvider);
        _counts = new JobsCounts(reader);
        _changes = new JobsChangeSource(Id, reader, timeProvider, options.ChangePageSize, options.ChangeOverlapWindow);
        _commands = new JobsCommands(
            Id,
            reader,
            writer,
            scheduler,
            publisher,
            timeProvider,
            forwarding,
            commandsLogger,
            textMasker
        );
        _api = new JobsModuleApi(reader, scheduler, notifier, timeProvider, forwarding);
        _create = new JobsCreateEndpoints(reader, writer, timeProvider);
        _traceLimit = options.TraceLimit;
        GroupIds = [_sources.SameCorrelationGroupId, _sources.ChainGroupId, _sources.CronJobGroupId];
    }

    public string Id => JobsDashboardOptions.ModuleId;

    public string DisplayName => "Jobs";

    public DashboardModuleAssets Assets { get; } = JobsAssets.Create();

    public IReadOnlyList<string> GroupIds { get; }

    public IReadOnlyList<DashboardCommand> Commands => _commands.Commands;

    public void MapEndpoints(DashboardModuleEndpoints endpoints)
    {
        Argument.IsNotNull(endpoints);

        _api.Map(endpoints);
        _create.Map(endpoints);
    }

    public Task<IReadOnlyList<DashboardAttentionItem>> GetAttentionAsync(
        DashboardAttentionRequest request,
        CancellationToken cancellationToken
    )
    {
        return _sources.GetAttentionAsync(_commands.RequeueId, cancellationToken);
    }

    public Task<IReadOnlyList<DashboardFigure>> GetOverviewAsync(
        DashboardOverviewRequest request,
        CancellationToken cancellationToken
    )
    {
        return _sources.GetOverviewAsync(cancellationToken);
    }

    public Task<IReadOnlyList<DashboardScheduleTrack>> GetScheduleAsync(
        DashboardOverviewRequest request,
        CancellationToken cancellationToken
    )
    {
        return _sources.GetScheduleAsync(cancellationToken);
    }

    public Task<IReadOnlyDictionary<string, DashboardCount>> GetCountsAsync(
        DashboardCountsRequest request,
        CancellationToken cancellationToken
    )
    {
        return _counts.GetCountsAsync(cancellationToken);
    }

    public Task<IReadOnlyList<DashboardObject>> ResolveAsync(
        DashboardResolveRequest request,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(request);

        return _sources.ResolveAsync(request.Query, cancellationToken);
    }

    public Task<IReadOnlyList<DashboardRelatedGroup>> GetRelatedAsync(
        DashboardRelatedRequest request,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(request);

        return _sources.GetRelatedAsync(request.Target, cancellationToken);
    }

    public Task<DashboardTraceAnswer> GetTraceAsync(DashboardTraceRequest request, CancellationToken cancellationToken)
    {
        Argument.IsNotNull(request);

        return _sources.GetTraceAsync(request.CorrelationId, _traceLimit, cancellationToken);
    }

    public Task<DashboardPayload?> GetPayloadAsync(DashboardPayloadRequest request, CancellationToken cancellationToken)
    {
        Argument.IsNotNull(request);

        return _sources.GetPayloadAsync(request.Target, cancellationToken);
    }

    public Task<string> GetStartCursorAsync(CancellationToken cancellationToken)
    {
        return _changes.GetStartCursorAsync(cancellationToken);
    }

    public Task<DashboardChangeBatch> ReadChangesAsync(string cursor, CancellationToken cancellationToken)
    {
        Argument.IsNotNull(cursor);

        return _changes.ReadChangesAsync(cursor, cancellationToken);
    }

    public Task<IReadOnlyList<DashboardCommandAvailability>> GetAllowedCommandsAsync(
        DashboardAllowedCommandsRequest request,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(request);

        return _commands.GetAllowedAsync(request, cancellationToken);
    }

    public Task<DashboardCommandResult> ExecuteAsync(
        DashboardCommandRequest request,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(request);

        return _commands.ExecuteAsync(request, cancellationToken);
    }

    public Task<DashboardOperationScope> PrepareAsync(
        DashboardOperationScopeRequest request,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(request);

        return _commands.PrepareAsync(request, cancellationToken);
    }

    public Task<DashboardOperationChunk> RunChunkAsync(
        DashboardOperationChunkRequest request,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(request);

        return _commands.RunChunkAsync(request, cancellationToken);
    }
}
