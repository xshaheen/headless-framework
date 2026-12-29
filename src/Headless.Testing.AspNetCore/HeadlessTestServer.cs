// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using System.Net;
using System.Net.Sockets;
using System.Runtime.ExceptionServices;
using System.Security.Claims;
using Headless.Caching;
using Headless.Checks;
using Headless.Context;
using Headless.Encryption;
using Headless.Hosting;
using Headless.MultiTenancy;
using Headless.Testing.Database;
using Headless.Testing.Database.Internal;
using Headless.Testing.DependencyInjection;
using Headless.Threading;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Headless.Testing.AspNetCore;

/// <summary>
/// A test server wrapping <see cref="WebApplicationFactory{TEntryPoint}"/> with auto-registered
/// <see cref="FakeTimeProvider"/>, DI scope management, readiness waiting, and time advancement helpers.
/// </summary>
/// <remarks>
/// <para>
/// Designed as a building block for collection fixtures. Implements both <see cref="IAsyncLifetime"/>
/// (for xUnit fixture support) and <see cref="IAsyncDisposable"/> (for <c>await using</c> patterns).
/// Dispose is idempotent — safe to call from both xUnit lifecycle and consumer code.
/// </para>
/// <para>
/// Unless <see cref="InitialTimeProvider"/> is set, the server registers a <see cref="FakeTimeProvider"/> before
/// <c>configureTestServices</c> runs, so the delegate can replace it. Only <see cref="AdvanceTime"/> and
/// <see cref="SetTime"/> need a fake clock.
/// </para>
/// <para>
/// Every server has its own <see cref="IHostIdentityAccessor.HostName"/>, because Coordination treats two hosts with
/// one host name as one cluster node. When the application and the delegates leave the host name to discovery, the
/// server appends <c>-server-</c> and a random token to it. A host name that differs from the discovered one is kept.
/// </para>
/// </remarks>
/// <param name="configureTestServices">DI registrations applied after the application's own.</param>
/// <param name="configureWebHost">Web host configuration, such as settings and the environment.</param>
/// <param name="configureHost">
/// Generic host configuration that has no web host equivalent, such as
/// <see cref="HostingHostBuilderExtensions.UseDefaultServiceProvider(IHostBuilder, Action{ServiceProviderOptions})"/>,
/// host options, or a logging provider that plugs into <see cref="IHostBuilder"/>. Runs after
/// <paramref name="configureWebHost"/>, just before the host is built.
/// </param>
/// <param name="warmupTimeout">
/// How long the host may take to finish the warm-ups that gate its readiness. Defaults to 60 seconds.
/// </param>
/// <param name="setupResources">
/// Whether the host provisions its resources (tables, queues, containers) when it starts, as
/// <c>AddDeployStepsOnStartup</c> does. Defaults to <see langword="true"/>, because a host start otherwise
/// only verifies them. An application that registers the startup deploy steps itself keeps its own choice. Pass
/// <see langword="false"/> for a test whose resources already exist or that tests the check.
/// </param>
/// <param name="seed">
/// Whether the host runs its seeders when it starts, as <c>AddDeployStepsOnStartup</c> does, so definitions and
/// scheduled jobs exist before the tests run. Defaults to <see langword="true"/>.
/// </param>
/// <param name="verifyResources">
/// Whether the host runs resource startup checks (<see cref="ResourceStartupCheck.FailStart"/> and
/// <see cref="ResourceStartupCheck.GateReadiness"/>) when it starts. Defaults to <see langword="true"/>. Pass
/// <see langword="false"/> for database-free host tests that exercise middleware, routing, rate limiting, CORS,
/// OpenAPI, or serialization without external stores; this calls
/// <c>services.DisableResourceStartupChecks()</c> before <paramref name="configureTestServices"/> runs, so a test can
/// still opt individual kinds back in.
/// </param>
/// <param name="waitForWarmup">
/// Whether <see cref="InitializeAsync"/> waits for gating <see cref="IWarmup"/> steps to complete before returning.
/// Defaults to <see langword="true"/>. Pass <see langword="false"/> alongside <c>setupResources: false</c>,
/// <c>seed: false</c>, and <c>verifyResources: false</c> for database-free host tests whose store-backed warm-ups
/// cannot finish without a database.
/// </param>
public sealed class HeadlessTestServer<TProgram>(
    Action<IServiceCollection>? configureTestServices = null,
    Action<IWebHostBuilder>? configureWebHost = null,
    Action<IHostBuilder>? configureHost = null,
    TimeSpan? warmupTimeout = null,
    bool setupResources = true,
    bool seed = true,
    bool verifyResources = true,
    bool waitForWarmup = true
) : IAsyncLifetime
    where TProgram : class
{
    private readonly Action<IServiceCollection>? _configureTestServices = configureTestServices;
    private readonly Action<IWebHostBuilder>? _configureWebHost = configureWebHost;
    private readonly Action<IHostBuilder>? _configureHost = configureHost;
    private readonly TimeSpan _warmupTimeout = warmupTimeout ?? TimeSpan.FromSeconds(60);
    private readonly List<(Func<IServiceProvider, CancellationToken, Task> Check, TimeSpan Timeout)> _readinessChecks =
    [];
    private Action<DatabaseResetOptions>? _configureDatabaseReset;
    private readonly SemaphoreSlim _initGate = new(1, 1);
    private readonly SemaphoreSlim _resetGate = new(1, 1);
    private volatile WebApplicationFactory<TProgram>? _factory;
    private volatile bool _initStarted;
    private DatabaseReset? _databaseReset;
    private DbConnection? _resetConnection;
    private Func<IServiceProvider, DbConnection>? _resetConnectionProvider;
    private Func<Exception, bool>? _additionalTransientExceptionFilter;
    private int _resetMaxAttempts;
    private Func<int, TimeSpan>? _resetRetryDelay;
    private volatile bool _disposed;
    private HostIdentityOptions? _hostIdentity;
    private HeadlessTestServer<TProgram>? _owner;
    private int _variantCount;
    private readonly string _hostNameSuffix = $"-server-{Guid.NewGuid().ToString("N")[..8]}";

    // Guards _variants and _disposal together, so a variant is either adopted before disposal takes its list of
    // variants, or refused after it: never both, which would dispose it from two places at once.
    private readonly Lock _lifecycleLock = new();
    private readonly HashSet<HeadlessTestServer<TProgram>> _variants = [];
    private Task? _disposal;

    internal Func<DatabaseReset, DbConnection, CancellationToken, Task> ResetAction { get; set; } =
        (reset, connection, cancellationToken) => reset.ResetOnceAsync(connection, cancellationToken);

    /// <summary>
    /// Runs inside <see cref="DeriveAsync"/> after the variant started and before this server adopts it, so a test can
    /// start this server's disposal inside that window.
    /// </summary>
    internal Func<Task>? VariantStarted { get; set; }

    /// <summary>
    /// The clock to install before provisioning and seeding. An explicit clock wins over the host configuration
    /// delegates, as it does for <see cref="DeriveAsync"/>. Leave unset for the default fake clock.
    /// </summary>
    public TimeProvider? InitialTimeProvider { get; init; }

    /// <summary>
    /// The <see cref="System.TimeProvider"/> the test host resolves after initialization.
    /// </summary>
    public TimeProvider TimeProvider { get; private set; } = null!;

    /// <summary>The underlying <see cref="WebApplicationFactory{TEntryPoint}"/> for advanced scenarios.</summary>
    /// <remarks>
    /// Do not vary host settings with <c>Factory.WithWebHostBuilder(...)</c>: the derived factory skips the initializer
    /// wait, the readiness checks, the shared clock, and database reset, and it lives until this server is disposed, so
    /// every call keeps another host and its connection pool alive. Use <see cref="DeriveAsync"/> instead.
    /// </remarks>
    public WebApplicationFactory<TProgram> Factory
    {
        get
        {
            // Surface ObjectDisposedException after disposal rather than the misleading
            // "not initialized" message — _factory is also null once disposed.
            Ensure.NotDisposed(_disposed, this);
            return _factory
                ?? throw new InvalidOperationException("Server not initialized. Call InitializeAsync() first.");
        }
    }

    /// <summary>The root service provider of the test host.</summary>
    public IServiceProvider Services => Factory.Services;

    /// <summary>Creates an <see cref="HttpClient"/> backed by the in-memory test server.</summary>
    public HttpClient CreateClient()
    {
        return Factory.CreateClient();
    }

    /// <summary>Creates an <see cref="HttpClient"/> with the specified options.</summary>
    public HttpClient CreateClient(WebApplicationFactoryClientOptions options)
    {
        return Factory.CreateClient(options);
    }

    /// <summary>
    /// Creates an <see cref="HttpClient"/> whose requests reach the application with
    /// <see cref="Microsoft.AspNetCore.Http.ConnectionInfo.RemoteIpAddress"/> set to <paramref name="remoteIpAddress"/>,
    /// for code that reads the client IP, such as rate limiting, audit, or IP allow-lists.
    /// </summary>
    /// <remarks>
    /// The in-memory server sets no remote address, so without this every request reaches the application with a
    /// <see langword="null"/> <see cref="Microsoft.AspNetCore.Http.ConnectionInfo.RemoteIpAddress"/>. Middleware that
    /// rewrites the address, such as forwarded-headers handling, still runs after it.
    /// </remarks>
    /// <param name="remoteIpAddress">The client address every request from this client carries.</param>
    /// <param name="options">
    /// The base address, redirect, and cookie handling. Defaults to <see cref="WebApplicationFactory{TEntryPoint}.ClientOptions"/>,
    /// the options <see cref="CreateClient()"/> uses.
    /// </param>
    /// <returns>The client. Dispose it when the test ends.</returns>
    /// <exception cref="InvalidOperationException">Thrown when the server is not initialized.</exception>
    /// <exception cref="ObjectDisposedException">Thrown when the server has been disposed.</exception>
    public HttpClient CreateClient(IPAddress remoteIpAddress, WebApplicationFactoryClientOptions? options = null)
    {
        Argument.IsNotNull(remoteIpAddress);

        return Factory.CreateClient(remoteIpAddress, options);
    }

    /// <summary>Advances <see cref="TimeProvider"/> by the specified duration.</summary>
    /// <returns>The new UTC time after advancement.</returns>
    /// <exception cref="InvalidOperationException">
    /// Thrown when the server is not initialized, or when the host's <see cref="TimeProvider"/> is not a
    /// <see cref="FakeTimeProvider"/>.
    /// </exception>
    public DateTimeOffset AdvanceTime(TimeSpan delta)
    {
        var clock = _GetFakeClock();
        clock.Advance(delta);
        return clock.GetUtcNow();
    }

    /// <summary>Sets <see cref="TimeProvider"/> to the specified UTC time.</summary>
    /// <returns>The new UTC time.</returns>
    /// <exception cref="InvalidOperationException">
    /// Thrown when the server is not initialized, or when the host's <see cref="TimeProvider"/> is not a
    /// <see cref="FakeTimeProvider"/>.
    /// </exception>
    public DateTimeOffset SetTime(DateTimeOffset value)
    {
        var clock = _GetFakeClock();
        clock.SetUtcNow(value);
        return clock.GetUtcNow();
    }

    private FakeTimeProvider _GetFakeClock()
    {
        return TimeProvider switch
        {
            FakeTimeProvider fake => fake,
            null => throw new InvalidOperationException("Server not initialized. Call InitializeAsync() first."),
            var other => throw new InvalidOperationException(
                $"Moving time needs a {nameof(FakeTimeProvider)}, but the test host resolves "
                    + $"{nameof(System.TimeProvider)} as '{other.GetType().FullName}'. Register a {nameof(FakeTimeProvider)} "
                    + "in configureTestServices, or drive time through the clock you registered."
            ),
        };
    }

    /// <summary>
    /// Registers a readiness check that runs after host startup during <see cref="InitializeAsync"/>.
    /// Must be called before <see cref="InitializeAsync"/>.
    /// </summary>
    /// <param name="check">
    /// An async check receiving the root <see cref="IServiceProvider"/>. The check should complete
    /// (return) when the service is ready, or poll internally until ready.
    /// </param>
    /// <param name="timeout">
    /// Maximum time to wait for the check to complete. Defaults to 30 seconds.
    /// </param>
    /// <returns>This instance for method chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="check"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="timeout"/> is less than or equal to zero.</exception>
    /// <exception cref="InvalidOperationException">
    /// Thrown when called after <see cref="InitializeAsync"/> has started.
    /// </exception>
    /// <exception cref="TimeoutException">
    /// Thrown during <see cref="InitializeAsync"/> when the check does not complete within
    /// <paramref name="timeout"/>.
    /// </exception>
    public HeadlessTestServer<TProgram> AddReadinessCheck(Func<IServiceProvider, Task> check, TimeSpan? timeout = null)
    {
        Argument.IsNotNull(check);

        return AddReadinessCheck((services, _) => check(services), timeout);
    }

    /// <summary>
    /// Registers a cancellable readiness check that runs after host startup during <see cref="InitializeAsync"/>.
    /// Must be called before <see cref="InitializeAsync"/>.
    /// </summary>
    /// <param name="check">
    /// An async check receiving the root <see cref="IServiceProvider"/> and a <see cref="CancellationToken"/> that is
    /// cancelled when <paramref name="timeout"/> elapses.
    /// </param>
    /// <param name="timeout">
    /// Maximum time to wait for the check to complete. Defaults to 30 seconds.
    /// </param>
    /// <returns>This instance for method chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="check"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="timeout"/> is less than or equal to zero and not <see cref="Timeout.InfiniteTimeSpan"/>.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// Thrown when called after <see cref="InitializeAsync"/> has started.
    /// </exception>
    /// <exception cref="TimeoutException">
    /// Thrown during <see cref="InitializeAsync"/> when the check does not complete within
    /// <paramref name="timeout"/>.
    /// </exception>
    public HeadlessTestServer<TProgram> AddReadinessCheck(
        Func<IServiceProvider, CancellationToken, Task> check,
        TimeSpan? timeout = null
    )
    {
        Argument.IsNotNull(check);

        var resolvedTimeout = timeout ?? TimeSpan.FromSeconds(30);
        if (resolvedTimeout != Timeout.InfiniteTimeSpan)
        {
            Argument.IsPositive(resolvedTimeout, nameof(timeout));
        }

        if (_factory is not null || _initStarted)
        {
            throw new InvalidOperationException("Cannot configure after initialization.");
        }

        _readinessChecks.Add((check, resolvedTimeout));
        return this;
    }

    /// <summary>
    /// Starts a second server for the same application with extra settings layered on this server's configuration,
    /// for a test that needs the host configured differently. The variant gets the same lifecycle guarantees as this
    /// server: it waits for the host's warm-ups, runs this server's readiness checks, and supports
    /// <see cref="ResetDatabaseAsync"/> with this server's reset configuration.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The variant runs this server's <c>configureTestServices</c>, <c>configureWebHost</c>, and <c>configureHost</c>
    /// delegates first, then <paramref name="configureTestServices"/>, <paramref name="configureWebHost"/>, and
    /// <paramref name="configureHost"/>, so the extra settings win and the variant reaches the same containers and
    /// databases. It shares this server's <see cref="TimeProvider"/> unless <paramref name="timeProvider"/> gives it
    /// its own, registered after every delegate so none can replace it: advancing either shared clock advances both,
    /// so rows one host writes and the other reads agree on the time.
    /// </para>
    /// <para>
    /// The variant always gets its own <see cref="IHostIdentityAccessor"/>, registered after every delegate: the same
    /// <see cref="IHostIdentityAccessor.ApplicationName"/> as this server, and a
    /// <see cref="IHostIdentityAccessor.HostName"/> of this server's host name followed by <c>-variant-</c> and a
    /// number. Two hosts with one host name are one cluster node to Coordination, so a variant on this server's name
    /// would take over its membership.
    /// </para>
    /// <para>
    /// The variant is a separate host with its own background services, connection pools, and DI container. Dispose it
    /// at the end of the test (<c>await using</c>) to stop its host and release its connections. Disposing it never
    /// affects this server. Disposing this server disposes every variant still running.
    /// </para>
    /// </remarks>
    /// <param name="configureTestServices">DI registrations applied after this server's own.</param>
    /// <param name="configureWebHost">Web host configuration applied after this server's own.</param>
    /// <param name="configureHost">Generic host configuration applied after this server's own.</param>
    /// <param name="timeProvider">
    /// The clock the variant runs on instead of this server's, such as a separate <see cref="FakeTimeProvider"/> for a
    /// node whose time must not move with this one. When <see langword="null"/>, the variant shares this server's
    /// clock.
    /// </param>
    /// <returns>The initialized variant.</returns>
    /// <exception cref="InvalidOperationException">
    /// Thrown when this server is not initialized, or when the variant's initialization fails (see
    /// <see cref="InitializeAsync"/>).
    /// </exception>
    /// <exception cref="ObjectDisposedException">
    /// Thrown when this server's disposal has begun, including while the variant was starting; such a variant is
    /// disposed before the exception is thrown.
    /// </exception>
    /// <exception cref="TimeoutException">
    /// Thrown when the variant's warm-ups or a readiness check of the variant do not complete in time.
    /// </exception>
    public async Task<HeadlessTestServer<TProgram>> DeriveAsync(
        Action<IServiceCollection>? configureTestServices = null,
        Action<IWebHostBuilder>? configureWebHost = null,
        Action<IHostBuilder>? configureHost = null,
        TimeProvider? timeProvider = null
    )
    {
        // A disposal in progress would refuse the variant anyway, after paying for its host start.
        Ensure.NotDisposed(_disposed || Volatile.Read(ref _disposal) is not null, this);

        if (_factory is null)
        {
            throw new InvalidOperationException("Server not initialized. Call InitializeAsync() before DeriveAsync().");
        }

        var parentIdentity = Services.GetService<IHostIdentityAccessor>();
        var ordinal = Interlocked.Increment(ref _variantCount);
        var hostIdentity = new HostIdentityOptions
        {
            ApplicationName = parentIdentity?.ApplicationName,
            HostName = string.Create(
                CultureInfo.InvariantCulture,
                $"{parentIdentity?.HostName ?? Environment.MachineName}-variant-{ordinal}"
            ),
        };

        var baseConfigureTestServices = _configureTestServices;
        var baseConfigureWebHost = _configureWebHost;
        var baseConfigureHost = _configureHost;

        var variant = new HeadlessTestServer<TProgram>(
            services =>
            {
                baseConfigureTestServices?.Invoke(services);
                configureTestServices?.Invoke(services);
            },
            builder =>
            {
                baseConfigureWebHost?.Invoke(builder);
                configureWebHost?.Invoke(builder);
            },
            builder =>
            {
                baseConfigureHost?.Invoke(builder);
                configureHost?.Invoke(builder);
            },
            _warmupTimeout,
            setupResources,
            seed,
            verifyResources,
            waitForWarmup
        )
        {
            InitialTimeProvider = timeProvider ?? TimeProvider,
            _hostIdentity = hostIdentity,
            _configureDatabaseReset = _configureDatabaseReset,
            _owner = this,
        };
        variant._readinessChecks.AddRange(_readinessChecks);

        try
        {
            await variant.InitializeAsync().ConfigureAwait(false);
        }
        catch
        {
            await variant.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        if (VariantStarted is { } variantStarted)
        {
            await variantStarted().ConfigureAwait(false);
        }

        bool adopted;

        lock (_lifecycleLock)
        {
            adopted = _disposal is null && _variants.Add(variant);
        }

        if (!adopted)
        {
            // This server's disposal already took its list of variants, so it never sees this one.
            await variant.DisposeAsync().ConfigureAwait(false);
            throw new ObjectDisposedException(typeof(HeadlessTestServer<TProgram>).FullName);
        }

        return variant;
    }

    /// <summary>
    /// Configures database reset via <see cref="DatabaseReset"/>. Must be called before
    /// <see cref="InitializeAsync"/>. Requires <see cref="DatabaseResetOptions.ConnectionProvider"/>
    /// to be set.
    /// </summary>
    /// <param name="configure">Delegate that configures the <see cref="DatabaseResetOptions"/>.</param>
    /// <returns>This instance for method chaining.</returns>
    /// <exception cref="InvalidOperationException">
    /// Thrown when called after <see cref="InitializeAsync"/> has started.
    /// </exception>
    public HeadlessTestServer<TProgram> ConfigureDatabaseReset(Action<DatabaseResetOptions> configure)
    {
        if (_factory is not null || _initStarted)
        {
            throw new InvalidOperationException("Cannot configure after initialization.");
        }

        _configureDatabaseReset = configure;
        return this;
    }

    /// <summary>
    /// Resets the database using the configured <see cref="DatabaseReset"/>. Schema discovery runs lazily on the first
    /// call (after migrations have completed during host startup). Thread-safe for concurrent test execution.
    /// </summary>
    /// <remarks>
    /// <para>
    /// After the rows are gone, the reset clears the state this process cached from them: every
    /// <c>IInMemoryCache</c> the host registers, default or named, and the data keys held by
    /// <c>IDataKeyCacheInvalidator</c>. It does the same on the server this one was derived from and on every running
    /// derived server.
    /// </para>
    /// <para>
    /// It never flushes a distributed cache, including the L2 of a hybrid cache, because other tests may share that
    /// store. It also leaves a separately constructed server's memory alone.
    /// </para>
    /// </remarks>
    /// <exception cref="InvalidOperationException">
    /// Reset is not configured, the connection provider is missing, or all reset attempts failed transiently.
    /// On exhaustion, the inner exception is the last failure.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <see cref="DatabaseResetOptions.RetryDelay"/> returned a negative delay or one too long for <see cref="Task.Delay(TimeSpan)"/>.
    /// </exception>
    /// <param name="cancellationToken">
    /// Token used to cancel connection opening, retry delays, and database reset commands. When omitted,
    /// <see cref="TestContext.Current"/> supplies the active test's cancellation token.
    /// </param>
    public async Task ResetDatabaseAsync(CancellationToken cancellationToken = default)
    {
        if (_configureDatabaseReset is null)
        {
            throw new InvalidOperationException(
                "Database reset is not configured. Call ConfigureDatabaseReset() before InitializeAsync()."
            );
        }

        cancellationToken = DatabaseResetSupport.ResolveCancellationToken(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        Ensure.NotDisposed(_disposed, this);

        await _resetGate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            Ensure.NotDisposed(_disposed, this);

            if (_databaseReset is null)
            {
                var options = new DatabaseResetOptions();
                _configureDatabaseReset(options);

                _resetConnectionProvider = options.ConnectionProvider
                    ?? throw new InvalidOperationException(
                        $"{nameof(DatabaseResetOptions)}.{nameof(DatabaseResetOptions.ConnectionProvider)} must be set."
                    );
                _additionalTransientExceptionFilter = options.AdditionalTransientExceptionFilter;
                _resetMaxAttempts = options.MaxAttempts;
                _resetRetryDelay = options.RetryDelay;
                _resetConnection = _resetConnectionProvider(Services);

                try
                {
                    await _OpenResetConnectionAsync(_resetConnection, cancellationToken).ConfigureAwait(false);

                    _databaseReset = await DatabaseReset
                        .CreateAsync(_resetConnection, Services, options, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (Exception initializationException)
                {
                    var failedConnection = _resetConnection;
                    _resetConnection = null;

                    try
                    {
                        await failedConnection.DisposeAsync().ConfigureAwait(false);
                    }
                    catch (Exception disposalException)
                    {
                        // Preserve the initialization failure while retaining cleanup diagnostics.
                        initializationException.Data["ResetConnectionDisposalException"] = disposalException;
                    }

                    throw;
                }
            }

            var attempt = 0;
            try
            {
                await TransientRetry
                    .RunAsync(
                        async token =>
                        {
                            // A failed reset can leave a connection unusable even when it still reports Open.
                            if (++attempt > 1 || _resetConnection?.State != System.Data.ConnectionState.Open)
                            {
                                await _ReplaceResetConnectionAsync(token).ConfigureAwait(false);
                            }

                            await ResetAction(_databaseReset, _resetConnection!, token).ConfigureAwait(false);
                        },
                        ex => _IsTransientResetException(ex, cancellationToken),
                        _resetMaxAttempts,
                        failedAttempt =>
                            Argument.IsPositiveOrZero(
                                _resetRetryDelay!(failedAttempt),
                                paramName: nameof(DatabaseResetOptions.RetryDelay)
                            ),
                        System.TimeProvider.System,
                        cancellationToken
                    )
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
                when (attempt == _resetMaxAttempts && _IsTransientResetException(ex, cancellationToken))
            {
                var message =
                    attempt == 1
                        ? "Database reset failed after 1 attempt."
                        : string.Create(
                            CultureInfo.InvariantCulture,
                            $"Database reset failed after {attempt} attempts."
                        );
                throw new InvalidOperationException(message, ex);
            }

            await _ClearInProcessCachesAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _resetGate.Release();
        }
    }

    // Servers derived from one another share a database, so rows deleted through any of them leave all of them stale.
    private async Task _ClearInProcessCachesAsync(CancellationToken cancellationToken)
    {
        var root = this;

        while (root._owner is { } owner)
        {
            root = owner;
        }

        foreach (var server in root._SelfAndVariants())
        {
            if (server._factory is not { } factory)
            {
                continue;
            }

            try
            {
                await _ClearInProcessCachesAsync(factory.Services, cancellationToken).ConfigureAwait(false);
            }
            catch (ObjectDisposedException) when (Volatile.Read(ref server._disposal) is not null)
            {
                // A related server stopped while we were clearing it, and its memory went with it.
            }
        }
    }

    private IEnumerable<HeadlessTestServer<TProgram>> _SelfAndVariants()
    {
        HeadlessTestServer<TProgram>[] variants;

        lock (_lifecycleLock)
        {
            variants = [.. _variants];
        }

        return variants.SelectMany(variant => variant._SelfAndVariants()).Prepend(this);
    }

    // Only the in-process tier: flushing a distributed cache would also drop entries of tests sharing that store.
    private static async Task _ClearInProcessCachesAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        services.GetService<IDataKeyCacheInvalidator>()?.Clear();

        var caches = new HashSet<IInMemoryCache>(ReferenceEqualityComparer.Instance);

        // The local tier of a default hybrid cache is registered only as IInMemoryCache.
        if (services.GetService<IInMemoryCache>() is { } localCache)
        {
            caches.Add(localCache);
        }

        // A test overriding a distributed or hybrid cache may register an IInMemoryCache only as ICache.
        if (services.GetService<ICache>() is IInMemoryCache defaultCache)
        {
            caches.Add(defaultCache);
        }

        if (services.GetService<ICacheProvider>() is { } cacheProvider)
        {
            foreach (var name in cacheProvider.RegisteredNames)
            {
                if (cacheProvider.GetCacheOrNull(name) is IInMemoryCache namedCache)
                {
                    caches.Add(namedCache);
                }
            }
        }

        foreach (var cache in caches)
        {
            await cache.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private bool _IsTransientResetException(Exception exception, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested || _ContainsCancellation(exception))
        {
            return false;
        }

        return _IsTransientResetFailure(exception);
    }

    private static bool _ContainsCancellation(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is OperationCanceledException)
            {
                return true;
            }

            if (current is AggregateException aggregate)
            {
                foreach (var inner in aggregate.InnerExceptions)
                {
                    if (_ContainsCancellation(inner))
                    {
                        return true;
                    }
                }

                return false;
            }
        }

        return false;
    }

    private bool _IsTransientResetFailure(Exception exception)
    {
        return exception is DbException or IOException or SocketException
            || (exception.InnerException is not null && _IsTransientResetFailure(exception.InnerException))
            || _additionalTransientExceptionFilter?.Invoke(exception) == true;
    }

    private async Task _ReplaceResetConnectionAsync(CancellationToken cancellationToken)
    {
        var previous = _resetConnection;
        _resetConnection = null;

        if (previous is not null)
        {
            try
            {
                await previous.DisposeAsync().ConfigureAwait(false);
            }
#pragma warning disable CA1031, ERP022 // The discarded connection is being replaced; disposal failures must not block opening a fresh one.
            catch (Exception)
            {
                // Intentionally ignored so a broken connection's DisposeAsync does not prevent opening a fresh one.
            }
#pragma warning restore CA1031, ERP022
        }

        var next = _resetConnectionProvider!(Services);
        _resetConnection = next;
        await _OpenResetConnectionAsync(next, cancellationToken).ConfigureAwait(false);
    }

    private static async Task _OpenResetConnectionAsync(DbConnection connection, CancellationToken cancellationToken)
    {
        try
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (cancellationToken.IsCancellationRequested && ex is not OperationCanceledException)
        {
            throw new OperationCanceledException("Database reset was cancelled.", ex, cancellationToken);
        }
    }

    /// <summary>Creates a DI scope, invokes <paramref name="action"/>, and disposes the scope.</summary>
    /// <param name="action">Delegate that receives the scoped <see cref="IServiceProvider"/>.</param>
    /// <returns>The value returned by <paramref name="action"/>.</returns>
    public async Task<T> ExecuteScopeAsync<T>(Func<IServiceProvider, Task<T>> action)
    {
        await using var scope = Services.CreateAsyncScope();
        return await action(scope.ServiceProvider).ConfigureAwait(false);
    }

    /// <summary>
    /// Creates a DI scope, wires <paramref name="principal"/> to an ambient
    /// <see cref="Microsoft.AspNetCore.Http.HttpContext"/> via <c>TestHttpContextExtensions.SetHttpContext</c>,
    /// invokes <paramref name="action"/>, and disposes the scope.
    /// </summary>
    /// <param name="action">Delegate that receives the scoped <see cref="IServiceProvider"/>.</param>
    /// <param name="principal">The claims principal to associate with the request context.</param>
    /// <returns>The value returned by <paramref name="action"/>.</returns>
    public async Task<T> ExecuteScopeAsync<T>(Func<IServiceProvider, Task<T>> action, ClaimsPrincipal principal)
    {
        await using var scope = Services.CreateAsyncScope();
        scope.ServiceProvider.SetHttpContext(principal, (System.Net.IPAddress?)null);
        return await action(scope.ServiceProvider).ConfigureAwait(false);
    }

    /// <summary>
    /// Creates a DI scope, makes <paramref name="tenantId"/> the current tenant through the scope's
    /// <see cref="ICurrentTenant"/>, invokes <paramref name="action"/>, and disposes the scope. The tenant that was
    /// current before the call is restored afterwards, also when <paramref name="action"/> throws.
    /// </summary>
    /// <param name="action">Delegate that receives the scoped <see cref="IServiceProvider"/>.</param>
    /// <param name="tenantId">The tenant to run as, or <see langword="null"/> to run with no current tenant.</param>
    /// <returns>The value returned by <paramref name="action"/>.</returns>
    /// <exception cref="InvalidOperationException">
    /// Thrown when the host registers no <see cref="ICurrentTenant"/>, or registers one that does not apply the change,
    /// such as <see cref="NullCurrentTenant"/>.
    /// </exception>
    public async Task<T> ExecuteScopeAsync<T>(Func<IServiceProvider, Task<T>> action, string? tenantId)
    {
        await using var scope = Services.CreateAsyncScope();
        using var tenantScope = _ChangeTenant(scope.ServiceProvider, tenantId);
        return await action(scope.ServiceProvider).ConfigureAwait(false);
    }

    /// <summary>Creates a DI scope, invokes <paramref name="action"/>, and disposes the scope.</summary>
    /// <param name="action">Delegate that receives the scoped <see cref="IServiceProvider"/>.</param>
    public async Task ExecuteScopeAsync(Func<IServiceProvider, Task> action)
    {
        await using var scope = Services.CreateAsyncScope();
        await action(scope.ServiceProvider).ConfigureAwait(false);
    }

    /// <summary>
    /// Creates a DI scope, wires <paramref name="principal"/> to an ambient
    /// <see cref="Microsoft.AspNetCore.Http.HttpContext"/> via <c>TestHttpContextExtensions.SetHttpContext</c>,
    /// invokes <paramref name="action"/>, and disposes the scope.
    /// </summary>
    /// <param name="action">Delegate that receives the scoped <see cref="IServiceProvider"/>.</param>
    /// <param name="principal">The claims principal to associate with the request context.</param>
    public async Task ExecuteScopeAsync(Func<IServiceProvider, Task> action, ClaimsPrincipal principal)
    {
        await using var scope = Services.CreateAsyncScope();
        scope.ServiceProvider.SetHttpContext(principal, (System.Net.IPAddress?)null);
        await action(scope.ServiceProvider).ConfigureAwait(false);
    }

    /// <summary>
    /// Creates a DI scope, makes <paramref name="tenantId"/> the current tenant through the scope's
    /// <see cref="ICurrentTenant"/>, invokes <paramref name="action"/>, and disposes the scope. The tenant that was
    /// current before the call is restored afterwards, also when <paramref name="action"/> throws.
    /// </summary>
    /// <param name="action">Delegate that receives the scoped <see cref="IServiceProvider"/>.</param>
    /// <param name="tenantId">The tenant to run as, or <see langword="null"/> to run with no current tenant.</param>
    /// <exception cref="InvalidOperationException">
    /// Thrown when the host registers no <see cref="ICurrentTenant"/>, or registers one that does not apply the change,
    /// such as <see cref="NullCurrentTenant"/>.
    /// </exception>
    public async Task ExecuteScopeAsync(Func<IServiceProvider, Task> action, string? tenantId)
    {
        await using var scope = Services.CreateAsyncScope();
        using var tenantScope = _ChangeTenant(scope.ServiceProvider, tenantId);
        await action(scope.ServiceProvider).ConfigureAwait(false);
    }

    private static IDisposable _ChangeTenant(IServiceProvider scopedServices, string? tenantId)
    {
        var currentTenant = scopedServices.GetService<ICurrentTenant>()
            ?? throw new InvalidOperationException(
                $"Running a scope as a tenant needs an {nameof(ICurrentTenant)} registration in the test host. "
                    + "Register the application's tenancy, or a TestCurrentTenant in configureTestServices."
            );

        var tenantScope = currentTenant.Change(tenantId);

        // A no-op implementation such as NullCurrentTenant would otherwise run the action with no tenant at all.
        if (!string.Equals(currentTenant.Id, tenantId, StringComparison.Ordinal))
        {
            tenantScope.Dispose();

            throw new InvalidOperationException(
                $"The test host's {nameof(ICurrentTenant)} ('{currentTenant.GetType().Name}') did not make '{tenantId}' "
                    + "the current tenant. Register the application's tenancy, or a TestCurrentTenant in "
                    + "configureTestServices."
            );
        }

        return tenantScope;
    }

    /// <summary>Starts the test host, registers the fake time provider, and runs readiness checks.</summary>
    /// <exception cref="InvalidOperationException">
    /// Thrown when <see cref="DisposeAsync"/> has already been called.
    /// </exception>
    /// <exception cref="TimeoutException">
    /// Thrown when the host's warm-ups or a registered readiness check do not complete
    /// within its configured timeout.
    /// </exception>
    public async ValueTask InitializeAsync()
    {
        _initStarted = true;

        if (_factory is not null)
        {
            return;
        }

        Ensure.NotDisposed(_disposed, this);

        await _initGate.WaitAsync().ConfigureAwait(false);

        WebApplicationFactory<TProgram>? factory = null;

        try
        {
            Ensure.NotDisposed(_disposed, this);

            if (_factory is not null)
            {
                return;
            }

#pragma warning disable CA2000 // Ownership transferred to _factory on success; finally disposes on failure
            var serverFactory = new ServerFactory(
                _configureTestServices,
                _configureWebHost,
                _configureHost,
                InitialTimeProvider,
                _hostIdentity,
                _hostNameSuffix,
                setupResources,
                seed,
                verifyResources
            );
            factory = serverFactory;
#pragma warning restore CA2000

            TimeProvider timeProvider;

            try
            {
                // Force host startup — triggers ConfigureTestServices
                _ = serverFactory.Services;

                timeProvider = serverFactory.Services.GetRequiredService<TimeProvider>();

                // Wait for the warm-ups that gate readiness (definition caches, the topology check, Jobs activation), so a
                // test starts on the same host an orchestrator would send traffic to.
                if (waitForWarmup)
                {
                    using var cts = new CancellationTokenSource(_warmupTimeout);

                    try
                    {
                        await serverFactory.Services.WaitForWarmupAsync(cts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException ex) when (cts.IsCancellationRequested)
                    {
                        throw new TimeoutException(
                            string.Create(
                                CultureInfo.InvariantCulture,
                                $"The host did not finish warming up within {_warmupTimeout.TotalSeconds:F0}s: {ex.Message}"
                            ),
                            ex
                        );
                    }
                }

                // Execute readiness checks sequentially
                foreach (var (check, timeout) in _readinessChecks)
                {
                    using var cts = new CancellationTokenSource(timeout);
                    var checkTask = check(serverFactory.Services, cts.Token);

                    try
                    {
                        await checkTask.WaitAsync(cts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException ex) when (cts.IsCancellationRequested)
                    {
                        // Observe any later fault from the abandoned check (for example ObjectDisposedException once
                        // the failed host disposes below) so it never raises TaskScheduler.UnobservedTaskException.
                        checkTask.Forget();

                        throw new TimeoutException(
                            string.Create(
                                CultureInfo.InvariantCulture,
                                $"Readiness check timed out after {timeout.TotalSeconds:F0}s."
                            ),
                            ex
                        );
                    }
                }
            }
            catch (Exception ex) when (serverFactory.StartupFault.TryGetFaultFor(ex) is { } fault)
            {
                ExceptionDispatchInfo.Throw(fault);
                throw;
            }

            TimeProvider = timeProvider;
            _factory = factory;
            factory = null; // ownership transferred; suppress CA2000
        }
        finally
        {
            if (factory is not null)
            {
                await factory.DisposeAsync().ConfigureAwait(false);
            }

            _initGate.Release();
        }
    }

    /// <summary>
    /// Disposes every variant <see cref="DeriveAsync"/> started that is still running, then the underlying factory,
    /// database connection, and test host. Idempotent: a call made while a disposal is in progress waits for it to
    /// finish, and only the first call reports its failures.
    /// </summary>
    /// <exception cref="AggregateException">
    /// Thrown after this server has stopped when one or more derived servers failed to stop, or when both its database
    /// reset connection and its host failed to stop; holds each derived server's failure first, then this server's.
    /// A single failure of this server's own, with every derived server stopped, is thrown as it was raised.
    /// </exception>
    public async ValueTask DisposeAsync()
    {
        // Never faulted, so a caller that overlaps the first disposal waits for it without repeating its failures.
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? inProgress;
        HeadlessTestServer<TProgram>[] variants = [];

        lock (_lifecycleLock)
        {
            inProgress = _disposal;

            if (inProgress is null)
            {
                _disposal = completion.Task;
                variants = [.. _variants];
            }
        }

        if (inProgress is not null)
        {
            await inProgress.ConfigureAwait(false);
            return;
        }

        try
        {
            await _DisposeCoreAsync(variants).ConfigureAwait(false);
        }
        finally
        {
            completion.SetResult();
        }
    }

    private async Task _DisposeCoreAsync(HeadlessTestServer<TProgram>[] variants)
    {
        // Variants first: they run against the same containers and databases, and stop cleanly only while those exist.
        // A variant that fails to stop must not keep this server's host running, so its failure is raised afterwards.
        List<Exception>? failures = null;

        foreach (var variant in variants)
        {
            try
            {
                await variant.DisposeAsync().ConfigureAwait(false);
            }
#pragma warning disable CA1031 // Rethrown below, once this server's own host has stopped
            catch (Exception ex)
#pragma warning restore CA1031
            {
                (failures ??= []).Add(ex);
            }
        }

        var variantFailureCount = failures?.Count ?? 0;

        // Acquire both gates to ensure no initialization or reset is in flight.
        await _initGate.WaitAsync().ConfigureAwait(false);
        await _resetGate.WaitAsync().ConfigureAwait(false);

        try
        {
            _disposed = true;

            // Each step runs even when the one before it failed: a reset connection that fails to close must not
            // keep the host running.
            if (_resetConnection is not null)
            {
                try
                {
                    await _resetConnection.DisposeAsync().ConfigureAwait(false);
                }
#pragma warning disable CA1031 // Rethrown below, once the host has stopped
                catch (Exception ex)
#pragma warning restore CA1031
                {
                    (failures ??= []).Add(ex);
                }

                _resetConnection = null;
            }

            if (_factory is not null)
            {
                try
                {
                    await _factory.DisposeAsync().ConfigureAwait(false);
                }
#pragma warning disable CA1031 // Rethrown below, together with the variants' failures
                catch (Exception ex)
#pragma warning restore CA1031
                {
                    (failures ??= []).Add(ex);
                }

                _factory = null;
            }

            if (_owner is { } owner)
            {
                lock (owner._lifecycleLock)
                {
                    owner._variants.Remove(this);
                }
            }
        }
        finally
        {
            _resetGate.Release();
            _initGate.Release();
            _initGate.Dispose();
            _resetGate.Dispose();
        }

        switch (failures)
        {
            case null:
                return;
            // A server with no failing variant reports its own failure as it was thrown.
            case [var ownFailure] when variantFailureCount == 0:
                ExceptionDispatchInfo.Throw(ownFailure);
                break;
            default:
                throw new AggregateException("Disposing this server or a server derived from it failed.", failures);
        }
    }

    private sealed record ServerHostIdentity(string ApplicationName, string HostName) : IHostIdentityAccessor;

    private sealed class ServerFactory(
        Action<IServiceCollection>? configureTestServices,
        Action<IWebHostBuilder>? configureWebHost,
        Action<IHostBuilder>? configureHost,
        TimeProvider? sharedClock,
        HostIdentityOptions? hostIdentity,
        string hostNameSuffix,
        bool setupResources,
        bool seed,
        bool verifyResources
    ) : WebApplicationFactory<TProgram>
    {
        internal HostStartupFaultRecorder StartupFault { get; } = new();

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.ConfigureTestServices(services =>
            {
                // The fake clock goes first so configureTestServices can replace it.
                if (sharedClock is null)
                {
                    services.AddTestTimeProvider();
                }

                // A TryAdd, so the deploy steps the application registered (ProvisionAndPurge, say) stay; and before
                // configureTestServices, so a test that asks for other steps replaces these.
                if (setupResources || seed)
                {
                    services.TryAddDeployStepsOnStartup(options =>
                    {
                        options.Resources = setupResources
                            ? ResourceStartupAction.Provision
                            : ResourceStartupAction.None;
                        options.Seed = seed;
                    });
                }

                if (!verifyResources)
                {
                    services.DisableResourceStartupChecks();
                }

                configureTestServices?.Invoke(services);

                // A derived server re-runs the base delegates, and a delegate that constructs its clock inline would
                // otherwise give the variant a second clock that advancing the base server never moves.
                _ApplyVariantOverrides(services);
            });

            configureWebHost?.Invoke(builder);
        }

        protected override IHost CreateHost(IHostBuilder builder)
        {
            configureHost?.Invoke(builder);

            // Service callbacks a configureHost delegate adds run after the test services above, so a clock or host
            // identity it registers would otherwise replace the variant's own.
            if (sharedClock is not null || hostIdentity is not null)
            {
                builder.ConfigureServices(services => _ApplyVariantOverrides(services));
            }

            // A derived server already got its host name from the server it came from.
            if (hostIdentity is null)
            {
                builder.ConfigureServices(_UseOwnHostName);
            }

            // Last, after every test and host callback, so a test that clears or replaces the logging providers keeps
            // the recorder.
            builder.ConfigureServices(StartupFault.AddTo);

            // Last for the same reason: it goes ahead of every startup filter registered so far.
            builder.ConfigureServices(services => services.AddRateLimiterRelease());

            return StartupFault.CreateHost(() => base.CreateHost(builder));
        }

        // Decorates rather than replaces, so the name the application resolves is what decides.
        private void _UseOwnHostName(IServiceCollection services)
        {
            services.AddHeadlessHostIdentity();
            services.DecorateWith<IHostIdentityAccessor>(
                (inner, provider) =>
                {
                    var discovered = new HostIdentityAccessor(
                        new HostIdentityOptions(),
                        provider.GetRequiredService<IBuildInformationAccessor>(),
                        provider.GetRequiredService<IGuidGenerator>()
                    ).HostName;

                    return string.Equals(inner.HostName, discovered, StringComparison.Ordinal)
                        ? new ServerHostIdentity(inner.ApplicationName, inner.HostName + hostNameSuffix)
                        : inner;
                }
            );
        }

        private void _ApplyVariantOverrides(IServiceCollection services)
        {
            if (sharedClock is not null)
            {
                services.RemoveAll<TimeProvider>();
                services.AddSingleton(sharedClock);
            }

            // The application's own call registers the identity with TryAdd, and re-running it in the variant would
            // keep the base server's host name, so the variant's identity replaces it.
            if (hostIdentity is not null)
            {
                services.RemoveAll<IHostIdentityAccessor>();
                services.AddHeadlessHostIdentity(options =>
                {
                    options.ApplicationName = hostIdentity.ApplicationName;
                    options.HostName = hostIdentity.HostName;
                });
            }
        }
    }
}
