// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Dashboard;

namespace Headless.RateLimiting;

/// <summary>
/// The Rate limits dashboard module: the attempt-limit purposes the app declares, a lookup of one subject's current
/// window, and a confirmed, reasoned reset of that window. The subject travels only in a request body or a command
/// argument; every answer and the operator log carry its fingerprint instead.
/// </summary>
/// <remarks>
/// Its sidebar count <c>purposes</c> is the number of purposes <see cref="IAttemptPurposeCatalog"/> serves. Its one object kind is
/// <c>rate-limit-subject</c>, identified as <c>{purpose}:{fingerprint}</c>, and its one command is
/// <c>rate-limiting.reset</c> (<see cref="RateLimitingCommands"/>). Its own API is mapped by <see cref="RateLimitingApi"/>.
/// </remarks>
internal sealed class RateLimitingModule : IDashboardModule, IDashboardCountSource, IDashboardCommandSource
{
    /// <summary>The sidebar count key of the declared purposes.</summary>
    public const string PurposesCountKey = "purposes";

    private readonly RateLimitingApi _api;
    private readonly RateLimitingCommands _commands;
    private readonly RateLimitingCatalogueReader _catalogue;

    public RateLimitingModule(
        IAttemptLimiter limiter,
        AttemptSubjectFingerprinter fingerprinter,
        IAttemptPurposeCatalog catalog,
        RateLimitingCatalogueReader catalogue
    )
    {
        Argument.IsNotNull(limiter);
        Argument.IsNotNull(fingerprinter);
        Argument.IsNotNull(catalog);
        Argument.IsNotNull(catalogue);

        _api = new RateLimitingApi(limiter, fingerprinter, catalog, catalogue);
        _commands = new RateLimitingCommands(Id, limiter, fingerprinter, catalog);
        _catalogue = catalogue;
    }

    public string Id => RateLimitingDashboardOptions.ModuleId;

    public string DisplayName => "Rate limits";

    public DashboardModuleAssets Assets { get; } = RateLimitingAssets.Create();

    public IReadOnlyList<DashboardCommand> Commands => _commands.Commands;

    public void MapEndpoints(DashboardModuleEndpoints endpoints)
    {
        Argument.IsNotNull(endpoints);

        _api.Map(endpoints);
    }

    public Task<IReadOnlyDictionary<string, DashboardCount>> GetCountsAsync(
        DashboardCountsRequest request,
        CancellationToken cancellationToken
    )
    {
        // Read on each request: the catalog can gain or drop a purpose while the host runs.
        IReadOnlyDictionary<string, DashboardCount> counts = new Dictionary<string, DashboardCount>(
            StringComparer.Ordinal
        )
        {
            [PurposesCountKey] = new() { Count = _catalogue.Count },
        };

        return Task.FromResult(counts);
    }

    public Task<IReadOnlyList<DashboardCommandAvailability>> GetAllowedCommandsAsync(
        DashboardAllowedCommandsRequest request,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(request);

        return Task.FromResult(_commands.GetAllowed(request.Targets));
    }

    public Task<DashboardCommandResult> ExecuteAsync(
        DashboardCommandRequest request,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(request);

        return _commands.ExecuteAsync(request, cancellationToken);
    }
}
