// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Headless.Dashboard;

/// <summary>
/// The endpoints that gather one answer from every module: <c>GET api/needs-you</c>, <c>GET api/overview</c>,
/// <c>POST api/resolve</c> (a pasted id), <c>POST api/trace</c> (one correlation id's tree),
/// <c>GET api/related?module=&amp;kind=&amp;id=</c> (one object's related objects), and <c>GET api/counts?product=</c>
/// (one product's sidebar counts). Each lists only the modules the user may view; a module that times out or fails
/// answers <c>stale: true</c> in its place, and a module that answers without some of its sources names them in
/// <c>unavailable</c>. A pasted id and a correlation id travel in a JSON body, never the URL, so no request log or
/// proxy records them.
/// </summary>
internal static class AggregationEndpoints
{
    /// <summary>The count past which the shell stops and reports <c>capped: true</c>.</summary>
    internal const long CountCap = 10_000;

    /// <summary>The longest pasted id the resolver accepts; ids are short, and the query reaches every module.</summary>
    private const int _MaxQueryLength = 256;

    /// <summary>The longest correlation id the framework writes, and so the longest one a trace can find.</summary>
    private const int _MaxCorrelationIdLength = 200;

    /// <summary>The Overview draws at most this many figures per module.</summary>
    private const int _MaxFigures = 3;

    /// <summary>Maps the endpoints on <paramref name="dashboard"/>, the route group at the dashboard's base path.</summary>
    internal static void Map(IEndpointRouteBuilder dashboard)
    {
        // Every module also filters by the session, but the endpoints still need one first: Basic and API key open
        // every module to any signed-in user, so without it they would answer anonymous callers too.
        dashboard
            .MapGet("/api/needs-you", _GetNeedsYouAsync)
            .RequireDashboardShellAccess(moduleId: null)
            .ExcludeFromDescription();
        dashboard
            .MapGet("/api/overview", _GetOverviewAsync)
            .RequireDashboardShellAccess(moduleId: null)
            .ExcludeFromDescription();
        dashboard
            .MapPost("/api/resolve", _ResolveAsync)
            .RequireDashboardShellAccess(moduleId: null)
            .RequireDashboardRequestIntegrity()
            .ExcludeFromDescription();
        // The id moved into the body; a GET would otherwise fall through to the API catch-all's 404, which reads as a
        // missing endpoint rather than a moved one.
        dashboard
            .MapGet("/api/resolve", static (HttpContext context) => _MethodNotAllowed(context))
            .RequireDashboardShellAccess(moduleId: null)
            .ExcludeFromDescription();
        dashboard
            .MapPost("/api/trace", _GetTraceAsync)
            .RequireDashboardShellAccess(moduleId: null)
            .RequireDashboardRequestIntegrity()
            .ExcludeFromDescription();
        dashboard
            .MapGet("/api/related", _GetRelatedAsync)
            .RequireDashboardShellAccess(moduleId: null)
            .ExcludeFromDescription();
        dashboard
            .MapGet("/api/counts", _GetCountsAsync)
            .RequireDashboardShellAccess(moduleId: null)
            .ExcludeFromDescription();
    }

    private static async Task<IResult> _GetNeedsYouAsync(HttpContext context, CancellationToken cancellationToken)
    {
        var user = context.User;
        var access = await _AccessAsync(context).ConfigureAwait(false);
        var mode = context
            .RequestServices.GetRequiredService<IOptionsMonitor<DashboardAuthenticationOptions>>()
            .Get(SetupDashboard.AuthenticationName)
            .Mode;
        AuthenticationProperties? session = null;
        if (mode == DashboardAuthenticationMode.Host)
        {
            session = (
                await DashboardHostSession
                    .AuthenticateAsync(context, SetupDashboard.AuthenticationName)
                    .ConfigureAwait(false)
            ).Properties;
        }

        // Materialize module data inside the fan-out boundary without touching HttpContext or scoped DI from
        // background threads; then evaluate recommended-command authorization sequentially on the request thread with
        // per-module fault isolation so a failing policy degrades only that module to stale.
        var answers = await _FanOut(context)
            .CallAsync<IDashboardAttentionSource, MaterializedAttention>(
                access,
                "attention",
                async (source, token) =>
                {
                    var result = await source
                        .GetAttentionAnswerAsync(new DashboardAttentionRequest { User = user }, token)
                        .ConfigureAwait(false);
                    var items = _MaterializeRequiredNonNull(result.Items, "attention items");
                    var unavailable = _Unavailable(result.UnavailableSources);

                    return new MaterializedAttention(items, unavailable);
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        var logger = context.RequestServices.GetRequiredService<ILogger<ModuleFanOut>>();
        var modules = new List<ModuleSection<AttentionItemResponse>>(answers.Count);

        foreach (var answer in answers)
        {
            if (answer is not { Stale: false, Result: { } attention })
            {
                modules.Add(
                    new ModuleSection<AttentionItemResponse>(
                        answer.Module.Id,
                        answer.Module.DisplayName,
                        answer.Stale,
                        [],
                        Unavailable: null
                    )
                );
                continue;
            }

            try
            {
                var commands = await _RecommendedCommandsAsync(
                        context,
                        user,
                        session,
                        mode,
                        answer.Module,
                        attention.Items,
                        cancellationToken
                    )
                    .ConfigureAwait(false);
                var projected = attention.Items.Select(item => _ToAttentionResponse(item, commands)).ToArray();

                modules.Add(
                    new ModuleSection<AttentionItemResponse>(
                        answer.Module.Id,
                        answer.Module.DisplayName,
                        Stale: false,
                        projected,
                        attention.Unavailable
                    )
                );
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                logger.ModuleFailed(exception, answer.Module.Id, "attention");
                modules.Add(
                    new ModuleSection<AttentionItemResponse>(
                        answer.Module.Id,
                        answer.Module.DisplayName,
                        Stale: true,
                        [],
                        Unavailable: null
                    )
                );
            }
        }

        return Results.Json(new ModulesResponse<AttentionItemResponse>([.. modules]), ShellJson.Web);
    }

    private static async Task<IResult> _GetOverviewAsync(HttpContext context, CancellationToken cancellationToken)
    {
        var request = new DashboardOverviewRequest { User = context.User };
        var answers = await _FanOut(context)
            .CallAsync<IDashboardOverviewSource, OverviewSection>(
                await _AccessAsync(context).ConfigureAwait(false),
                "overview",
                // One call per module under one timeout, with projection and numeric validation inside the boundary,
                // so a module's figures and strip fail or go stale together without taking down sibling modules.
                async (module, source, token) =>
                {
                    var overview = await source.GetOverviewAnswerAsync(request, token).ConfigureAwait(false);
                    var figures = _ProjectFigures(overview.Figures);
                    var tracks = _ProjectTracks(overview.Tracks);
                    var unavailable = _Unavailable(overview.UnavailableSources);

                    return new OverviewSection(
                        module.Id,
                        module.DisplayName,
                        Stale: false,
                        figures,
                        tracks,
                        unavailable
                    );
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        var modules = answers.Select(static answer =>
            answer is { Stale: false, Result: { } section }
                ? section
                : new OverviewSection(
                    answer.Module.Id,
                    answer.Module.DisplayName,
                    answer.Stale,
                    [],
                    [],
                    Unavailable: null
                )
        );

        return Results.Json(new OverviewResponse([.. modules]), ShellJson.Web);
    }

    private static async Task<IResult> _ResolveAsync(HttpContext context, CancellationToken cancellationToken)
    {
        var body = await _ReadBodyAsync<ResolveRequestBody>(context, cancellationToken).ConfigureAwait(false);
        var query = body?.Query?.Trim() ?? "";

        if (query.Length is 0 or > _MaxQueryLength)
        {
            return Results.BadRequest();
        }

        var user = context.User;
        var traceTemplate = _TraceTemplate(context);
        var answers = await _FanOut(context)
            .CallAsync<IDashboardObjectResolver, ObjectResponse[]>(
                await _AccessAsync(context).ConfigureAwait(false),
                "resolve",
                async (source, token) =>
                {
                    var objects = await source
                        .ResolveAsync(new DashboardResolveRequest { Query = query, User = user }, token)
                        .ConfigureAwait(false);

                    return
                    [
                        .. _MaterializeRequired(objects, "resolved objects")
                            .Select(o => _ToObjectResponse(o, traceTemplate)),
                    ];
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        var modules = answers.Select(static answer => _Section(answer, static items => items, static _ => []));

        return Results.Json(new ModulesResponse<ObjectResponse>([.. modules]), ShellJson.Web);
    }

    /// <summary>
    /// Asks every trace-capable module the user may view for the objects that carry one correlation id, and answers
    /// with them as one tree, each module's state, and how many trace-capable modules the user may not view.
    /// </summary>
    private static async Task<IResult> _GetTraceAsync(HttpContext context, CancellationToken cancellationToken)
    {
        var body = await _ReadBodyAsync<TraceRequestBody>(context, cancellationToken).ConfigureAwait(false);

        // Never trimmed: ids match ordinally, so "c-42 " is another id than "c-42".
        if (body?.CorrelationId is not { Length: > 0 and <= _MaxCorrelationIdLength } correlationId)
        {
            return Results.BadRequest();
        }

        var manifest = context.RequestServices.GetRequiredService<DashboardManifestProvider>().Manifest;
        var access = await _AccessAsync(context).ConfigureAwait(false);
        var request = new DashboardTraceRequest { CorrelationId = correlationId, User = context.User };
        var answers = await _FanOut(context)
            .CallAsync<IDashboardTraceSource, DashboardTraceAnswer>(
                access,
                "trace",
                async (source, token) =>
                {
                    var result = await source.GetTraceAsync(request, token).ConfigureAwait(false);
                    var items = _MaterializeRequiredNonNull(result.Items, "trace items");
                    var unavailable = _Unavailable(result.UnavailableSources) ?? [];

                    return result with
                    {
                        Items = items,
                        UnavailableSources = unavailable,
                    };
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        var hidden = manifest.Modules.Count(module =>
            module is { IsRefused: false, Module: IDashboardTraceSource } && !access.MayView(module.Id)
        );

        var entries = new List<TraceEntry>();
        var sections = new List<TraceSection>(answers.Count);

        foreach (var answer in answers)
        {
            if (answer is not { Stale: false, Result: { } result })
            {
                sections.Add(
                    new TraceSection(
                        answer.Module.Id,
                        answer.Module.DisplayName,
                        answer.Stale,
                        Unavailable: null,
                        Limited: false,
                        Count: 0,
                        List: null
                    )
                );

                continue;
            }

            var before = entries.Count;
            entries.AddRange(result.Items.Select(item => new TraceEntry(answer.Module.Id, item)));
            sections.Add(
                new TraceSection(
                    answer.Module.Id,
                    answer.Module.DisplayName,
                    Stale: false,
                    _Unavailable(result.UnavailableSources),
                    result.Limited,
                    entries.Count - before,
                    result.ListLink is { } link ? new TraceListResponse(link.Path, link.State) : null
                )
            );
        }

        var rows = TraceTreeBuilder.Build(entries).Select(static row => _ToTraceRow(row)).ToArray();

        return Results.Json(new TraceResponse(sections, rows, hidden), ShellJson.Web);
    }

    private static TraceRowResponse _ToTraceRow(TraceRow row)
    {
        var item = row.Item;

        return new TraceRowResponse(
            row.ModuleId,
            item.Target,
            item.Title,
            item.Status,
            item.StatusRole,
            item.At,
            item.TimestampKind switch
            {
                DashboardTraceTimestampKind.Due => "due",
                DashboardTraceTimestampKind.Added => "added",
                _ => "ran",
            },
            item.Node,
            row.Depth,
            row.Tags
        );
    }

    // A body the client did not send as JSON, or that does not parse, is refused like an empty one instead of failing
    // the request; a cross-site form cannot send JSON, so this also keeps form posts out.
    private static async Task<TBody?> _ReadBodyAsync<TBody>(HttpContext context, CancellationToken cancellationToken)
        where TBody : class
    {
        if (!context.Request.HasJsonContentType())
        {
            return null;
        }

        try
        {
            return await context
                .Request.ReadFromJsonAsync<TBody>(ShellJson.Web, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static IResult _MethodNotAllowed(HttpContext context)
    {
        context.Response.Headers.Allow = HttpMethods.Post;

        return Results.StatusCode(StatusCodes.Status405MethodNotAllowed);
    }

    private static async Task<IResult> _GetRelatedAsync(HttpContext context, CancellationToken cancellationToken)
    {
        var request = context.Request.Query;
        var moduleId = request["module"].ToString();
        var kind = request["kind"].ToString();
        var id = request["id"].ToString();

        if (moduleId.Length == 0 || kind.Length == 0 || id.Length == 0)
        {
            return Results.BadRequest();
        }

        var services = context.RequestServices;
        var manifest = services.GetRequiredService<DashboardManifestProvider>().Manifest;
        var fanOut = _FanOut(context);
        var user = context.User;

        var owner = manifest.Modules.FirstOrDefault(m => string.Equals(m.Id, moduleId, StringComparison.Ordinal));

        if (owner is not { IsRefused: false })
        {
            return Results.NotFound();
        }

        // Relating to an object the user may not see would describe that object through other modules.
        var access = await _AccessAsync(context).ConfigureAwait(false);

        if (!access.MayView(owner.Id))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        var target = new ObjectRef
        {
            Module = moduleId,
            Kind = kind,
            Id = id,
        };
        var answers = await fanOut
            .CallAsync<IDashboardRelatedSource, IReadOnlyList<DashboardRelatedGroup>>(
                access,
                "related",
                async (source, token) =>
                {
                    var rawGroups = await source
                        .GetRelatedAsync(new DashboardRelatedRequest { Target = target, User = user }, token)
                        .ConfigureAwait(false);

                    return _MaterializeRequired(rawGroups, "related groups")
                        .Select(static group =>
                            group is null
                                ? throw new InvalidOperationException("A module returned a null related group.")
                                : group with
                                {
                                    Items = _MaterializeRequiredNonNull(group.Items, "related group items"),
                                }
                        )
                        .ToArray();
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        var groups = _MergeRelated(answers, manifest.RelatedGroupIds, _TraceTemplate(context));
        var stale = answers
            .Where(static answer => answer.Stale)
            .Select(static answer => new StaleModuleResponse(answer.Module.Id, answer.Module.DisplayName))
            .ToArray();

        return Results.Json(new RelatedResponse(groups, stale), ShellJson.Web);
    }

    /// <summary>
    /// Answers every sidebar count of one product in one response, so the shell draws the sidebar's counts from one
    /// request. Two modules of one product that answer the same key keep the first registered module's count.
    /// </summary>
    private static async Task<IResult> _GetCountsAsync(HttpContext context, CancellationToken cancellationToken)
    {
        var productId = context.Request.Query["product"].ToString();

        if (productId.Length == 0)
        {
            return Results.BadRequest();
        }

        var manifest = context.RequestServices.GetRequiredService<DashboardManifestProvider>().Manifest;

        if (DashboardProducts.Find(productId) is not { } product)
        {
            return Results.NotFound();
        }

        var members = manifest.Modules.Where(module => !module.IsRefused && module.Product == product).ToArray();

        // A product no registered module joins has no tab, so it answers as an unknown one.
        if (members.Length == 0)
        {
            return Results.NotFound();
        }

        var access = await _AccessAsync(context).ConfigureAwait(false);

        if (!members.Any(module => access.MayView(module.Id)))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        var request = new DashboardCountsRequest { User = context.User };
        var answers = await _FanOut(context)
            .CallAsync<IDashboardCountSource, IReadOnlyDictionary<string, DashboardCount>>(
                access,
                "counts",
                module => module.Product == product,
                async (source, token) =>
                {
                    var rawCounts = await source.GetCountsAsync(request, token).ConfigureAwait(false);
                    var materialized = new Dictionary<string, DashboardCount>(StringComparer.Ordinal);
                    foreach (var (key, value) in _MaterializeRequired(rawCounts, "counts"))
                    {
                        materialized[key] = value with
                        {
                            UnavailableSources = _Unavailable(value.UnavailableSources) ?? [],
                        };
                    }

                    return materialized;
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        var counts = new Dictionary<string, CountResponse>(StringComparer.Ordinal);

        foreach (var answer in answers)
        {
            if (answer is not { Stale: false, Result: { } result })
            {
                continue;
            }

            foreach (var (key, value) in result)
            {
                var (count, capped) = CapCount(value.Count);
                counts.TryAdd(
                    key,
                    new CountResponse(count, capped || value.Capped, _Unavailable(value.UnavailableSources))
                );
            }
        }

        var stale = answers
            .Where(static answer => answer.Stale)
            .Select(static answer => new StaleModuleResponse(answer.Module.Id, answer.Module.DisplayName))
            .ToArray();

        return Results.Json(new CountsResponse(product.Id, counts, stale), ShellJson.Web);
    }

    /// <summary>
    /// Keeps the groups the host left enabled, in the host's order, and merges the groups that share a label, so two
    /// modules that both add <c>Published messages</c> show as one list.
    /// </summary>
    private static RelatedGroupResponse[] _MergeRelated(
        IReadOnlyList<ModuleAnswer<IReadOnlyList<DashboardRelatedGroup>>> answers,
        IReadOnlyList<string> enabledGroupIds,
        string? traceTemplate
    )
    {
        var rank = new Dictionary<string, int>(StringComparer.Ordinal);

        for (var i = 0; i < enabledGroupIds.Count; i++)
        {
            rank.TryAdd(enabledGroupIds[i], i);
        }

        var contributions = new List<(int Rank, DashboardRelatedGroup Group)>();

        foreach (var answer in answers)
        {
            if (answer.Stale || answer.Result is null)
            {
                continue;
            }

            var declared = ((IDashboardRelatedSource)answer.Module.Module).GroupIds;

            foreach (var group in answer.Result)
            {
                // A group the module never declared cannot be disabled by the host, so it is dropped like a disabled one.
                if (declared.Contains(group.Id, StringComparer.Ordinal) && rank.TryGetValue(group.Id, out var position))
                {
                    contributions.Add((position, group));
                }
            }
        }

        return
        [
            .. contributions
                .OrderBy(static contribution => contribution.Rank)
                .GroupBy(static contribution => contribution.Group.Label, StringComparer.Ordinal)
                .Select(label => new RelatedGroupResponse(
                    label.Key,
                    [.. label.Select(static contribution => contribution.Group.Id)],
                    [
                        .. label.SelectMany(contribution =>
                            contribution.Group.Items.Select(o => _ToObjectResponse(o, traceTemplate))
                        ),
                    ],
                    label.Any(static contribution => contribution.Group.HasMore)
                )),
        ];
    }

    private static ModuleSection<TItem> _Section<TResult, TItem>(
        ModuleAnswer<TResult> answer,
        Func<TResult, IReadOnlyList<TItem>> project,
        Func<TResult, IReadOnlyList<string>> unavailable
    )
    {
        if (answer is not { Stale: false, Result: { } result })
        {
            return new ModuleSection<TItem>(
                answer.Module.Id,
                answer.Module.DisplayName,
                answer.Stale,
                [],
                Unavailable: null
            );
        }

        return new ModuleSection<TItem>(
            answer.Module.Id,
            answer.Module.DisplayName,
            Stale: false,
            project(result),
            _Unavailable(unavailable(result))
        );
    }

    // Left out of the answer when every source answered, so a module that never reports one answers as it always has.
    private static string[]? _Unavailable(IReadOnlyList<string>? sources)
    {
        if (sources is null)
        {
            return null;
        }

        var materialized = sources.ToArray();
        return materialized.Length == 0 ? null : materialized;
    }

    private static T[] _MaterializeRequired<T>(IEnumerable<T>? source, string description)
    {
        if (source is null)
        {
            throw new InvalidOperationException($"A module returned null for {description}.");
        }

        return [.. source];
    }

    private static T[] _MaterializeRequiredNonNull<T>(IEnumerable<T>? source, string description)
        where T : class
    {
        var items = _MaterializeRequired(source, description);

        for (var i = 0; i < items.Length; i++)
        {
            if (items[i] is null)
            {
                throw new InvalidOperationException($"A module returned a null entry in {description}.");
            }
        }

        return items;
    }

    private static FigureResponse[] _ProjectFigures(IReadOnlyList<DashboardFigure>? figures)
    {
        var items = _MaterializeRequired(figures, "overview figures");
        var limit = Math.Min(items.Length, _MaxFigures);
        var projected = new FigureResponse[limit];

        for (var i = 0; i < limit; i++)
        {
            var figure = items[i] ?? throw new InvalidOperationException("A module returned a null overview figure.");
            if (!double.IsFinite(figure.Value))
            {
                throw new InvalidOperationException(
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"Overview figure '{figure.Id}' returned a non-finite value ({figure.Value})."
                    )
                );
            }

            if (figure.Comparison?.Value is { } previous && !double.IsFinite(previous))
            {
                throw new InvalidOperationException(
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"Overview figure '{figure.Id}' returned a non-finite comparison value ({previous})."
                    )
                );
            }

            projected[i] = FigureResponse.From(figure);
        }

        return projected;
    }

    private static DashboardScheduleTrack[] _ProjectTracks(IReadOnlyList<DashboardScheduleTrack>? tracks)
    {
        var items = _MaterializeRequired(tracks, "overview schedule tracks");
        var projected = new DashboardScheduleTrack[items.Length];

        for (var i = 0; i < items.Length; i++)
        {
            var track = items[i] ?? throw new InvalidOperationException("A module returned a null schedule track.");
            projected[i] = track with { Ticks = _MaterializeRequired(track.Ticks, "schedule track ticks") };
        }

        return projected;
    }

    /// <summary>
    /// Describes each command the module's items recommend, as <c>GET {module}/commands</c> does for this user, so the
    /// shell draws the button, its refusal, and its Operation confirm without another request. A command the module
    /// cannot run over a filter, or one the host disabled or hid from the UI, is left out, so its item offers none.
    /// </summary>
    private static async Task<Dictionary<string, JsonElement>> _RecommendedCommandsAsync(
        HttpContext context,
        ClaimsPrincipal user,
        AuthenticationProperties? session,
        DashboardAuthenticationMode? mode,
        MergedModule module,
        IReadOnlyList<DashboardAttentionItem> items,
        CancellationToken cancellationToken
    )
    {
        var described = new Dictionary<string, JsonElement>(StringComparer.Ordinal);

        if (module.Module is not IDashboardOperationRunner)
        {
            return described;
        }

        foreach (var item in items)
        {
            if (
                item is not { RecommendedCommandId: { } commandId, GroupFilter: not null }
                || described.ContainsKey(commandId)
            )
            {
                continue;
            }

            cancellationToken.ThrowIfCancellationRequested();

            var command = module.ServerCommands.FirstOrDefault(c =>
                string.Equals(c.Id, commandId, StringComparison.Ordinal) && c.Visibility.HasFlag(DashboardChannels.Ui)
            );

            if (command is null)
            {
                continue;
            }

            var refusal = await CommandAuthorization
                .GetRefusalAsync(context, user, session, mode, module.Id, command)
                .ConfigureAwait(false);
            described[commandId] = JsonSerializer.SerializeToElement(
                CommandDefinition.Create(command, supportsFilter: true, refusal),
                CommandEndpoints.JsonOptions
            );
        }

        return described;
    }

    private static AttentionItemResponse _ToAttentionResponse(
        DashboardAttentionItem item,
        Dictionary<string, JsonElement> commands
    )
    {
        var (count, capped) = CapCount(item.Count);
        var recommended =
            item is { RecommendedCommandId: { } commandId, GroupFilter: { } filter }
            && commands.TryGetValue(commandId, out var command)
                ? new RecommendedCommandResponse(command, filter)
                : null;

        return new AttentionItemResponse(
            item.Id,
            item.GroupKey,
            item.Title,
            item.Severity == DashboardAttentionSeverity.Critical ? "critical" : "warning",
            item.Kind == DashboardAttentionKind.HealthCheck ? "health-check" : "work",
            count,
            capped,
            item.Target,
            item.Since,
            item.LastSeenAt,
            item.RecentCount,
            recommended
        );
    }

    private static ObjectResponse _ToObjectResponse(DashboardObject value, string? traceTemplate)
    {
        return new ObjectResponse(
            value.Target,
            value.Title,
            value.Status,
            value.TraceId,
            TraceLink.Build(traceTemplate, value.TraceId)
        );
    }

    /// <summary>
    /// Stops a count at <see cref="CountCap"/>: a count above it is reported as the cap with <c>capped</c> set, so the
    /// shell shows <c>10,000+</c>.
    /// </summary>
    internal static (long Count, bool Capped) CapCount(long count)
    {
        return count > CountCap ? (CountCap, true) : (count, false);
    }

    // The per-module access the session reports to the page, so a module the page hides is never called here.
    private static Task<DashboardSessionSnapshot> _AccessAsync(HttpContext context)
    {
        return context.RequestServices.GetRequiredService<DashboardPermissions>().GetSessionSnapshotAsync(context);
    }

    private static ModuleFanOut _FanOut(HttpContext context)
    {
        return context.RequestServices.GetRequiredService<ModuleFanOut>();
    }

    private static string? _TraceTemplate(HttpContext context)
    {
        return context.RequestServices.GetRequiredService<IOptions<HeadlessDashboardOptions>>().Value.TraceLinkTemplate;
    }

    private sealed record ResolveRequestBody(string? Query);

    private sealed record TraceRequestBody(string? CorrelationId);

    /// <summary>
    /// A trace: each module's part, the tree's rows depth first, and how many trace-capable modules the user may not
    /// view, which the page states without naming them.
    /// </summary>
    private sealed record TraceResponse(
        IReadOnlyList<TraceSection> Modules,
        IReadOnlyList<TraceRowResponse> Rows,
        int Hidden
    );

    /// <summary>
    /// One module's part of a trace: <c>stale</c> when it failed, <c>unavailable</c> naming the sources that did not
    /// answer, <c>limited</c> when it stopped at its limit, and the list that shows the rest.
    /// </summary>
    private sealed record TraceSection(
        string Id,
        string DisplayName,
        bool Stale,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? Unavailable,
        bool Limited,
        int Count,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] TraceListResponse? List
    );

    private sealed record TraceListResponse(string Path, JsonElement? State);

    private sealed record TraceRowResponse(
        string Module,
        ObjectRef Target,
        string Title,
        string? Status,
        string? StatusRole,
        DateTimeOffset? At,
        string TimestampKind,
        string? Node,
        int Depth,
        IReadOnlyList<string> Tags
    );

    private sealed record ModulesResponse<TItem>(IReadOnlyList<ModuleSection<TItem>> Modules);

    /// <summary>
    /// One module's part of an answer: <c>stale</c> when the whole module failed, and <c>unavailable</c> naming the
    /// sources that did not answer when the module answered in part.
    /// </summary>
    private sealed record ModuleSection<TItem>(
        string Id,
        string DisplayName,
        bool Stale,
        IReadOnlyList<TItem> Items,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? Unavailable
    );

    private sealed record OverviewResponse(IReadOnlyList<OverviewSection> Modules);

    /// <summary>A module's Overview: its figures as <c>items</c>, as every section names them, and its strip tracks.</summary>
    private sealed record OverviewSection(
        string Id,
        string DisplayName,
        bool Stale,
        IReadOnlyList<FigureResponse> Items,
        IReadOnlyList<DashboardScheduleTrack> Tracks,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? Unavailable
    );

    /// <summary>One Overview figure as the shell reads it.</summary>
    private sealed record FigureResponse(
        string Id,
        string Label,
        double Value,
        string? Unit,
        FigureComparisonResponse? Comparison
    )
    {
        public static FigureResponse From(DashboardFigure figure) =>
            new(
                figure.Id,
                figure.Label,
                figure.Value,
                figure.Unit,
                figure.Comparison is { } comparison
                    ? new FigureComparisonResponse(
                        // Whole milliseconds, as every dashboard duration travels, so the shell reads a number.
                        (long)comparison.Period.TotalMilliseconds,
                        comparison.Value,
                        comparison.HigherIsBetter
                    )
                    : null
            );
    }

    /// <summary>
    /// A figure's comparison as data: the earlier period's length and its value (<see langword="null"/> when it has none), so the
    /// shell words the change and the period in the reader's locale.
    /// </summary>
    private sealed record FigureComparisonResponse(long PeriodMilliseconds, double? Value, bool HigherIsBetter);

    private sealed record MaterializedAttention(
        IReadOnlyList<DashboardAttentionItem> Items,
        IReadOnlyList<string>? Unavailable
    );

    private sealed record AttentionItemResponse(
        string Id,
        string GroupKey,
        string Title,
        string Severity,
        string Kind,
        long Count,
        bool Capped,
        ObjectRef? Target,
        DateTimeOffset? Since,
        DateTimeOffset? LastSeenAt,
        long RecentCount,
        RecommendedCommandResponse? Recommended
    );

    /// <summary>The command an item recommends, described for the user, and the filter that scopes its Operation.</summary>
    private sealed record RecommendedCommandResponse(JsonElement Command, JsonElement Filter);

    private sealed record ObjectResponse(
        ObjectRef Target,
        string Title,
        string? Status,
        string? TraceId,
        string? TraceUrl
    );

    private sealed record RelatedResponse(
        IReadOnlyList<RelatedGroupResponse> Groups,
        IReadOnlyList<StaleModuleResponse> Stale
    );

    private sealed record RelatedGroupResponse(
        string Label,
        IReadOnlyList<string> Ids,
        IReadOnlyList<ObjectResponse> Items,
        bool HasMore
    );

    private sealed record StaleModuleResponse(string Id, string DisplayName);

    private sealed record CountsResponse(
        string Product,
        IReadOnlyDictionary<string, CountResponse> Counts,
        IReadOnlyList<StaleModuleResponse> Stale
    );

    /// <summary>One count; <c>unavailable</c> names the sources it leaves out, so the shell shows <c>N+</c>.</summary>
    private sealed record CountResponse(
        long Count,
        bool Capped,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? Unavailable
    );
}
