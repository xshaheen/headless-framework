// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Dashboard;
using Headless.DevInbox.Dashboard.Internal;

namespace Headless.DevInbox.Dashboard;

/// <summary>
/// The Dev inbox dashboard module: the emails, SMS, and push notifications a Development host captured instead of
/// sending, one channel per capture store the host registered, with sidebar counts, id lookup, live changes, and
/// Delete and Clear commands.
/// </summary>
/// <remarks>
/// Its object kinds are <c>email</c>, <c>sms</c>, and <c>push</c>. A channel whose store the host did not register
/// serves no count, resolves nothing, and answers its routes with <c>404</c> <c>dev_inbox:channel_unconfigured</c>.
/// </remarks>
internal sealed class DevInboxModule
    : IDashboardModule,
        IDashboardCountSource,
        IDashboardObjectResolver,
        IDashboardChangeSource,
        IDashboardCommandSource,
        IDashboardOperationRunner
{
    private readonly DevInboxChannels _channels;
    private readonly DevInboxTemplateRegistry _templates;
    private readonly DevInboxEndpoints _endpoints;
    private readonly EmailContentEndpoints _content;
    private readonly TemplatePreviewEndpoints _templateEndpoints;
    private readonly DevInboxCommands _commands;
    private readonly DevInboxChangeSource _changes;

    public DevInboxModule(DevInboxStores stores, IDashboardEventPublisher publisher)
    {
        Argument.IsNotNull(stores);
        Argument.IsNotNull(publisher);

        _channels = new DevInboxChannels(stores);
        _templates = stores.Templates;
        _endpoints = new DevInboxEndpoints(_channels);
        _content = new EmailContentEndpoints(_channels.Email);
        _templateEndpoints = new TemplatePreviewEndpoints(_templates);
        _commands = new DevInboxCommands(Id, _channels, publisher);
        _changes = new DevInboxChangeSource(Id, _channels);
    }

    public string Id => DevInboxDashboardOptions.ModuleId;

    public string DisplayName => "Dev inbox";

    public DashboardModuleAssets Assets { get; } = DevInboxAssets.Create();

    /// <summary>Delete and Clear for each configured channel; an unconfigured channel offers neither.</summary>
    public IReadOnlyList<DashboardCommand> Commands => _commands.Commands;

    public void MapEndpoints(DashboardModuleEndpoints endpoints)
    {
        Argument.IsNotNull(endpoints);

        _endpoints.Map(endpoints);
        _content.Map(endpoints);
        _templateEndpoints.Map(endpoints);
    }

    public Task<IReadOnlyDictionary<string, DashboardCount>> GetCountsAsync(
        DashboardCountsRequest request,
        CancellationToken cancellationToken
    )
    {
        // An unregistered channel or template catalog stays out, so the sidebar reads its count as unknown rather than
        // zero. A store holds at most its capacity, so no count is capped.
        var counts = _channels.All.ToDictionary(
            static channel => channel.CountKey,
            static channel => new DashboardCount { Count = channel.Count },
            StringComparer.Ordinal
        );

        if (_templates.IsConfigured)
        {
            counts[TemplatePreviewEndpoints.CountKey] = new DashboardCount { Count = _templates.Count };
        }

        return Task.FromResult<IReadOnlyDictionary<string, DashboardCount>>(counts);
    }

    public Task<IReadOnlyList<DashboardObject>> ResolveAsync(
        DashboardResolveRequest request,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(request);

        var found = new List<DashboardObject>();

        if (DevInboxEndpoints.TryParseId(request.Query, out var id))
        {
            found.AddRange(_channels.All.Select(channel => channel.Describe(Id, id)).OfType<DashboardObject>());
        }

        if (_templates.Find(request.Query) is { } template)
        {
            found.Add(template.Describe(Id));
        }

        return Task.FromResult<IReadOnlyList<DashboardObject>>(found);
    }

    public Task<string> GetStartCursorAsync(CancellationToken cancellationToken)
    {
        return Task.FromResult(_changes.StartCursor());
    }

    public Task<DashboardChangeBatch> ReadChangesAsync(string cursor, CancellationToken cancellationToken)
    {
        Argument.IsNotNull(cursor);

        return Task.FromResult(_changes.ReadChanges(cursor));
    }

    public Task<IReadOnlyList<DashboardCommandAvailability>> GetAllowedCommandsAsync(
        DashboardAllowedCommandsRequest request,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(request);

        return _commands.GetAllowedAsync(request.Targets);
    }

    public Task<DashboardCommandResult> ExecuteAsync(
        DashboardCommandRequest request,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(request);

        return _commands.ExecuteAsync(request);
    }

    public Task<DashboardOperationScope> PrepareAsync(
        DashboardOperationScopeRequest request,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(request);

        return _commands.PrepareAsync(request);
    }

    public Task<DashboardOperationChunk> RunChunkAsync(
        DashboardOperationChunkRequest request,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(request);

        return _commands.RunChunkAsync(request);
    }
}
