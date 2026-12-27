// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Runtime.CompilerServices;
using Headless.MultiTenancy;
using Headless.UnitOfWork;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.ChangeTracking.Internal;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Headless.EntityFramework;

/// <summary>
/// Per-<see cref="DbContext"/> runtime that wires the tenant stamp, registers the
/// framework model conventions, and forwards <c>SaveChanges</c> to the
/// <see cref="IHeadlessSaveChangesPipeline"/> of the context's current service binding.
/// </summary>
/// <remarks>
/// <para>
/// The runtime separates what a context instance keeps for its whole life (the model, the EF configuration, the
/// change-tracker handlers) from what belongs to one use of it (the DI scope its collaborators come from). That split
/// is what makes the Headless bases poolable: EF snapshots the change-tracker handlers attached in the constructor
/// and restores them on every lease, while the scope is bound per lease and released before the instance returns
/// to the pool.
/// </para>
/// <para>
/// A context is bound to the DI scope that resolved it: explicitly by the Headless registrations, or, for a context
/// registered with plain EF Core, through its per-scope options, whose application provider is the scope that built
/// them. A context created outside any scope (a pooled or stock <c>IDbContextFactory</c>, or <see langword="new"/> with options
/// carrying the root provider) opens a private scope the first time it needs a scoped collaborator and disposes it
/// with the context, so read-only use creates no scope at all. Singletons (the ambient tenant, the guard options) are
/// read from the application provider without opening one.
/// </para>
/// </remarks>
internal sealed class HeadlessDbContextRuntime(DbContext db)
{
    private static readonly object _UnknownOriginalsMarker = new();

    private readonly DbContext _db = db;

    // Fixed for the instance's life: the options, and so the application provider, never change across leases.
    private IServiceProvider? _applicationServices;

    // Per lease. Cleared by Release before a pooled instance goes back to the pool.
    private IServiceProvider? _boundServices;
    private IServiceScope? _ownedScope;

    // Entities that were attached instead of queried. Their original values are whatever the application attached, not
    // what the database holds, until they are saved once. See _GetOriginalsKey for the key.
    private ConditionalWeakTable<object, object?>? _entitiesWithoutOriginals;

    // True once a registration or factory bound the context. An adopted or private scope is a fallback that an explicit
    // binding replaces, because something (such as a derived constructor) may read ServiceProvider before binding.
    private bool _explicitlyBound;

    // The unit last found over the context's connection by the replay registration, and the binding generation
    // at the last check. While the unit stays active or no new EF unit has been bound since the last check, a
    // later tracked entity skips the EF DI connection lookup and weak-table probe.
    private IUnitOfWork? _replayUnit;
    private long _checkedBindGeneration;
    private IHeadlessSaveChangesPipeline? _pipeline;
    private ICurrentTenant? _currentTenant;
    private TenantGuardOptions? _guardOptions;
    private ITenantWriteGuardBypass? _tenantWriteGuardBypass;

    /// <summary>
    /// Attaches the change-tracker handlers. Called once from the context constructor, after the runtime field is
    /// assigned: reading <see cref="DbContext.ChangeTracker"/> builds the model, which calls back into the context's
    /// <c>ConfigureConventions</c> and so into this runtime.
    /// </summary>
    public void AttachChangeTrackerHandlers()
    {
        // Attached in the constructor so EF's pool snapshot captures them and SetLease restores them on every lease;
        // handlers attached later would be dropped by the next lease. That makes this the one place to decide, and
        // the decision holds for the instance's life: its options, and so its model and guard setting, never change.
        _db.ChangeTracker.Tracked += _OnTrackedWithoutOriginals;
        _db.ChangeTracker.StateChanged += _OnDetached;

        // Only a relational context can share a unit of work's connection; another provider has no connection to read.
        if (_db.Database.IsRelational())
        {
            _db.ChangeTracker.Tracked += _OnTrackedForReplay;
            _db.ChangeTracker.StateChanged += _OnStateChangedForReplay;
        }

        if (!_TenantStampCanApply())
        {
            return;
        }

        _db.ChangeTracker.Tracking += _OnTracking;
        _db.ChangeTracker.StateChanging += _OnStateChanging;
    }

    /// <summary>
    /// Whether the tenant stamp could ever stamp an entity of this context: its model has a tenant-owned type and the
    /// write guard is on. Every tracked query row and accepted entry otherwise pays for handlers that do nothing.
    /// </summary>
    private bool _TenantStampCanApply()
    {
        // Reading the model builds it, which calls back into this runtime's ConfigureConventions.
        if (!HeadlessTenantPlan.ModelHasTenantOwnedTypes(_db.Model))
        {
            return false;
        }

        // Without an application provider the guard setting cannot be read here; the stamp checks it when it fires.
        return _db.GetApplicationServices()?.GetService<IOptions<TenantGuardOptions>>()?.Value.GuardWrites ?? true;
    }

    /// <summary>The ambient tenant, read on every access so a tenant change inside one lease is observed.</summary>
    public string? TenantId =>
        HeadlessTenantKey.NormalizeTenantId(
            (_currentTenant ??= _SingletonServices().GetRequiredService<ICurrentTenant>()).Id
        );

    /// <summary>
    /// The provider scoped collaborators resolve from: the bound scope, or the private scope opened on first use.
    /// </summary>
    public IServiceProvider ServiceProvider => _boundServices ??= _AdoptOptionsScope() ?? _OpenPrivateScope();

    internal bool IsGuardReadsEnabled => _GetGuardOptions().GuardReads;

    private TenantGuardOptions _GetGuardOptions() =>
        _guardOptions ??= _SingletonServices().GetRequiredService<IOptions<TenantGuardOptions>>().Value;

    private IServiceProvider _SingletonServices() => _boundServices ?? _GetApplicationServices();

    private IServiceProvider _GetApplicationServices() =>
        _applicationServices ??= _db.GetService<IDbContextOptions>()
            .FindExtension<CoreOptionsExtension>()
            ?.ApplicationServiceProvider
            ?? throw new InvalidOperationException(
                $"'{_db.GetType().Name}' has no service provider. Resolve it from DI, create it through "
                    + "IDbContextFactory, or build its options with UseApplicationServiceProvider(...)."
            );

    /// <summary>Binds this lease to the DI scope that resolved the context.</summary>
    public void Bind(IServiceProvider services)
    {
        if (ReferenceEquals(_boundServices, services))
        {
            _explicitlyBound = true;

            return;
        }

        if (_explicitlyBound)
        {
            throw new InvalidOperationException(
                $"'{_db.GetType().Name}' is already bound to a service scope. A context instance serves one scope at a time."
            );
        }

        // Replace a fallback binding: dispose the private scope it opened (an adopted scope is borrowed), and drop the
        // collaborators resolved from it.
        var fallbackScope = _ownedScope;
        _ownedScope = null;
        _pipeline = null;
        _currentTenant = null;
        _guardOptions = null;
        _tenantWriteGuardBypass = null;
        EndOwnedScope(fallbackScope);

        _boundServices = services;
        _explicitlyBound = true;
    }

    /// <summary>
    /// <see langword="true"/> while a scope's lease holds this pooled instance. The context's own dispose is then a
    /// no-op, as it is for EF Core's scoped pool lease: a consumer disposing a scope-resolved context early must not
    /// return an instance the scope still holds, or the scope's later dispose would return it a second time, possibly
    /// out from under the request that leased it in between.
    /// </summary>
    public bool IsScopeLeased { get; private set; }

    /// <summary>
    /// <see langword="true"/> while a built-in store saves on this context and the application configured a retrying
    /// execution strategy. A save then always runs in a transaction of the pipeline, because only that path refuses to
    /// repeat a command that ran past its timeout. The application's own saves keep what its strategy does.
    /// </summary>
    public bool RequiresSaveTransaction { get; set; }

    /// <summary>
    /// <see langword="true"/> while the context's own dispose must do nothing: a scope's lease holds the instance (see
    /// <see cref="IsScopeLeased"/>), or the context is ending the scope it owns, which disposes the context again when
    /// the scope resolved it.
    /// </summary>
    public bool IsDisposeSuppressed => IsScopeLeased || IsEndingOwnedScope;

    /// <summary><see langword="true"/> while <see cref="EndOwnedScope"/> disposes the scope this context owned.</summary>
    public bool IsEndingOwnedScope { get; private set; }

    /// <summary>Binds this pooled instance to the scope whose lease holds it until the scope ends.</summary>
    public void BindScopeLease(IServiceProvider services)
    {
        Bind(services);
        IsScopeLeased = true;
    }

    /// <summary>Ends the scope's hold, so the next dispose returns the instance to the pool.</summary>
    public void EndScopeLease() => IsScopeLeased = false;

    /// <summary>
    /// Binds this lease to <paramref name="scope"/> and takes ownership of it: the scope is disposed with the
    /// context. Used by the factory that creates a scope per context.
    /// </summary>
    public void BindOwnedScope(IServiceScope scope)
    {
        Bind(scope.ServiceProvider);
        _ownedScope = scope;
    }

    /// <summary>
    /// Clears the lease state and returns the scope this context owned, if any, for the caller to end with
    /// <see cref="EndOwnedScope"/> before the base context is disposed. Clearing comes first because disposing a pooled
    /// context returns it to the pool, where another caller may lease and bind it at once.
    /// </summary>
    public IServiceScope? Release()
    {
        // A unit the caller enlisted on this context and never completed must not follow the instance back into the
        // pool, where the next lease would refuse to save on its account.
        DbContextUnitOfWorkBinding.Unbind(_db);

        var ownedScope = _ownedScope;

        _ownedScope = null;
        IsScopeLeased = false;
        _explicitlyBound = false;
        _entitiesWithoutOriginals = null;
        _replayUnit = null;
        _checkedBindGeneration = 0;
        _boundServices = null;
        _pipeline = null;
        _currentTenant = null;
        _guardOptions = null;
        _tenantWriteGuardBypass = null;

        return ownedScope;
    }

    // Per-scope options carry the scope that built them, so a context EF activated in that scope belongs to it. The
    // scope is borrowed, not owned: whoever created it disposes it. Root (singleton) options are never adopted, since
    // scoped collaborators resolved from the root would live for the host's lifetime.
    private IServiceProvider? _AdoptOptionsScope()
    {
        var application = _GetApplicationServices();

        if (application.GetService<HeadlessRootServiceProvider>() is null || IsRootProvider(application))
        {
            return null;
        }

        return application.GetService<IServiceProvider>() ?? application;
    }

    /// <summary>
    /// Whether <paramref name="services"/> is the root provider, compared against the root a singleton captured. An
    /// unknown provider (no Headless services registered) is treated as not the root.
    /// </summary>
    public static bool IsRootProvider(IServiceProvider services)
    {
        var root = services.GetService<HeadlessRootServiceProvider>()?.Services;

        // Resolving IServiceProvider returns the provider's own scope, which normalizes the root ServiceProvider to the
        // root scope a singleton receives. This holds for Microsoft.Extensions.DependencyInjection.
        return root is not null && ReferenceEquals(services.GetService<IServiceProvider>() ?? services, root);
    }

    private IServiceProvider _OpenPrivateScope()
    {
        _ownedScope = _GetApplicationServices().GetRequiredService<IServiceScopeFactory>().CreateAsyncScope();
        _boundServices = _ownedScope.ServiceProvider;

        // The scope serves only this context, so the context's own registration resolves to it there: a domain-event
        // handler injecting the context type then receives the instance being saved, and with it the save's unit.
        if (_boundServices.GetService<HeadlessPrivateScopeOwner>() is { } owner)
        {
            owner.Context = _db;
        }

        return _boundServices;
    }

    private IHeadlessSaveChangesPipeline _GetPipeline() =>
        _pipeline ??= ServiceProvider.GetRequiredService<IHeadlessSaveChangesPipeline>();

    // The target state is checked before e.Entry, which allocates an EntityEntry: Tracking fires for every tracked
    // query row and StateChanging for every accepted entry, almost never for an add.
    private void _OnTracking(object? sender, EntityTrackingEventArgs e)
    {
        if (e.State == EntityState.Added)
        {
            _StampTenantOnAdded(e.Entry);
        }
    }

    private void _OnStateChanging(object? sender, EntityStateChangingEventArgs e)
    {
        if (e.NewState == EntityState.Added)
        {
            _StampTenantOnAdded(e.Entry);
        }
    }

    internal bool HasEntitiesWithoutOriginals => _entitiesWithoutOriginals is not null;

    internal bool HasUnknownOriginalValues(EntityEntry entry) =>
        _entitiesWithoutOriginals is { } tracked && tracked.TryGetValue(_GetOriginalsKey(entry), out _);

    internal void ForgetUnknownOriginalValues(EntityEntry entry) =>
        _entitiesWithoutOriginals?.Remove(_GetOriginalsKey(entry));

    internal void ForgetUnknownOriginalValues(IReadOnlyList<EntityEntry> entries)
    {
        if (_entitiesWithoutOriginals is not { } tracked)
        {
            return;
        }

        foreach (var entry in entries)
        {
            tracked.Remove(_GetOriginalsKey(entry));
        }
    }

    // Like the tenant handlers above, these two read what the event carries before e.Entry, which allocates.
    private void _OnTrackedWithoutOriginals(object? sender, EntityTrackedEventArgs e)
    {
        if (!e.FromQuery && e.Entry is { State: EntityState.Unchanged or EntityState.Modified } entry)
        {
            (_entitiesWithoutOriginals ??= []).AddOrUpdate(_GetOriginalsKey(entry), _UnknownOriginalsMarker);
        }
    }

    private void _OnDetached(object? sender, EntityStateChangedEventArgs e)
    {
        if (e.NewState == EntityState.Detached)
        {
            _entitiesWithoutOriginals?.Remove(_GetOriginalsKey(e.Entry));
        }
    }

    // ChangeTracker.Clear drops every entry without raising an event, so an entity key would outlive it. An entity that
    // is tracked again gets a new internal entry, and the weak table lets go of the old one.
#pragma warning disable EF1001 // EF has no public identity for one tracking of an entity: EntityEntry is a new wrapper on every access.
    private static InternalEntityEntry _GetOriginalsKey(EntityEntry entry) => entry.GetInfrastructure();
#pragma warning restore EF1001

    // A replayed RunAsync block runs over this context's tracker as the failed attempt left it, so a context that
    // tracks anything inside an active unit's attempt must be known to that unit even when it never looked the unit
    // up: the unit then refuses the replay instead of saving the attempt's rows a second time. StateChanged also
    // covers an entity tracked before the unit began and changed inside it, once EF detects the change.
    private void _OnTrackedForReplay(object? sender, EntityTrackedEventArgs e) => _RegisterWithActiveUnit();

    private void _OnStateChangedForReplay(object? sender, EntityStateChangedEventArgs e) => _RegisterWithActiveUnit();

    private void _RegisterWithActiveUnit()
    {
        if (_replayUnit is { State: UnitOfWorkState.Active })
        {
            return;
        }

        var generation = DbContextUnitOfWorkBinding.BindGeneration;

        if (_checkedBindGeneration == generation)
        {
            return;
        }

        _replayUnit = DbContextUnitOfWorkBinding.RegisterTrackingContext(_db);
        _checkedBindGeneration = generation;
    }

    private void _StampTenantOnAdded(EntityEntry entry)
    {
        var plan = HeadlessTenantPlan.For(entry.Metadata);

        if (
            plan.IsOwnedType
            || !plan.IsTenantOwned
            || !_GetGuardOptions().GuardWrites
            || (_tenantWriteGuardBypass ??= _SingletonServices().GetRequiredService<ITenantWriteGuardBypass>()).IsActive
        )
        {
            return;
        }

        var property = entry.Property(plan.TenantProperty!);
        if (HeadlessTenantKey.NormalizeTenantId(plan.TenantKey!.ToTenantId(property.CurrentValue)) is not null)
        {
            return;
        }

        var tenantId = TenantId
            ?? throw new MissingTenantContextException(
                $"Tenant-owned Added entry '{entry.Metadata.Name}' requires an ambient tenant before tracking."
            );

        // Required alternate keys enter EF's identity map during tracking, before Tracked/StateChanged fire.
        property.CurrentValue = plan.TenantKey.ToKey(tenantId);
    }

    // Retry classification: CrossTenantWriteException is non-transient. Callers wrapping
    // SaveChanges in retry policies (Polly, EF execution strategies that swallow EF-specific
    // exceptions) MUST exclude CrossTenantWriteException; retrying either fails identically or,
    // worse, persists the unsafe write if the ambient tenant context drifts between attempts.
    public async Task<int> SaveChangesAsync(
        Func<bool, CancellationToken, Task<int>> baseSaveChangesAsync,
        bool acceptAllChangesOnSuccess,
        CancellationToken cancellationToken
    )
    {
        return await _GetPipeline()
            .SaveChangesAsync(_db, baseSaveChangesAsync, acceptAllChangesOnSuccess, cancellationToken)
            .ConfigureAwait(false);
    }

    public int SaveChanges(Func<bool, int> baseSaveChanges, bool acceptAllChangesOnSuccess)
    {
        return _GetPipeline().SaveChanges(_db, baseSaveChanges, acceptAllChangesOnSuccess);
    }

    /// <summary>
    /// Ends a scope this context owned, which <see cref="Release"/> or a replaced fallback binding returned. The scope
    /// may have resolved this very instance (its own registration resolves to it, see
    /// <see cref="HeadlessPrivateScopeOwner"/>), and disposing the scope disposes what it resolved, so the context's own
    /// dispose is suppressed meanwhile. The caller ends the scope before disposing the base context: a pooled instance
    /// is still out of the pool then, so that nested dispose can never return it a second time.
    /// </summary>
    public void EndOwnedScope(IServiceScope? scope)
    {
        if (scope is null)
        {
            return;
        }

        IsEndingOwnedScope = true;

        try
        {
            DisposeOwnedScope(scope, _db.GetType());
        }
        finally
        {
            IsEndingOwnedScope = false;
        }
    }

    /// <inheritdoc cref="EndOwnedScope"/>
    public async ValueTask EndOwnedScopeAsync(IServiceScope? scope)
    {
        if (scope is null)
        {
            return;
        }

        IsEndingOwnedScope = true;

        try
        {
            await DisposeOwnedScopeAsync(scope, _db.GetType()).ConfigureAwait(false);
        }
        finally
        {
            IsEndingOwnedScope = false;
        }
    }

    /// <summary>
    /// Disposes a scope. A scope-dispose failure is logged rather than thrown, so it never stops the base context's
    /// disposal that follows, and never masks the primary exception of a creation failure or fallback rebinding.
    /// </summary>
    internal static void DisposeOwnedScope(IServiceScope? scope, Type contextType)
    {
        if (scope is null)
        {
            return;
        }

        // The provider is gone once the scope is disposed, so the logger is resolved first.
        var logger = scope.ServiceProvider.GetService<ILoggerFactory>()?.CreateLogger(contextType);

        try
        {
            scope.Dispose();
        }
        catch (Exception scopeEx)
        {
            logger?.LogOwnedScopeDisposeFailed(scopeEx);
        }
    }

    /// <inheritdoc cref="DisposeOwnedScope"/>
    internal static async ValueTask DisposeOwnedScopeAsync(IServiceScope? scope, Type contextType)
    {
        if (scope is null)
        {
            return;
        }

        var logger = scope.ServiceProvider.GetService<ILoggerFactory>()?.CreateLogger(contextType);

        try
        {
            // MS DI scopes may hold async-only-disposable scoped services.
            if (scope is IAsyncDisposable asyncScope)
            {
                await asyncScope.DisposeAsync().ConfigureAwait(false);
            }
            else
            {
                scope.Dispose();
            }
        }
        catch (Exception scopeEx)
        {
            logger?.LogOwnedScopeDisposeFailed(scopeEx);
        }
    }

    public void ConfigureConventions(ModelConfigurationBuilder builder)
    {
        var enumNaming = _db.GetService<IDbContextOptions>()
            .FindExtension<EnumNamingDbContextOptionsExtension>()
            ?.Naming;

        builder.Conventions.Add(_ => new HeadlessLocalizedTextModelConvention(_db.Database.ProviderName));
        // The entity mapping runs first: the tenant convention validates the finished mapping of each root.
        builder.Conventions.Add(services => new HeadlessEntityModelConvention(
            services.GetService<ILoggerFactory>()?.CreateLogger<HeadlessEntityModelConvention>()
                ?? NullLogger<HeadlessEntityModelConvention>.Instance
        ));
        builder.Conventions.Add(_ => new HeadlessTenantModelConvention(_db));
        // Last, because the enum naming it adds applies to the properties the entity mapping adds.
        builder.AddBuildingBlocksPrimitivesConvertersMappings(enumNaming);
    }
}
