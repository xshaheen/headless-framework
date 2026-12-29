// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using System.Runtime.ExceptionServices;
using Headless.Checks;
using Headless.Hosting.Testing;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing.Handlers;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace Microsoft.AspNetCore.Mvc.Testing;

/// <summary>
/// Extension methods for <see cref="WebApplicationFactory{TEntryPoint}"/>.
/// </summary>
public static class HeadlessWebApplicationFactoryExtensions
{
    /// <summary>
    /// Creates an <see cref="HttpClient"/> whose requests reach the application with
    /// <see cref="Microsoft.AspNetCore.Http.ConnectionInfo.RemoteIpAddress"/> set to
    /// <paramref name="remoteIpAddress"/>, for code that reads the client IP, such as rate limiting, audit, or IP
    /// allow-lists.
    /// </summary>
    /// <remarks>
    /// The in-memory test server sets no remote address, so without this every request reaches the application with a
    /// <see langword="null"/> <see cref="Microsoft.AspNetCore.Http.ConnectionInfo.RemoteIpAddress"/>. Middleware that
    /// rewrites the address, such as forwarded-headers handling, still runs after it.
    /// </remarks>
    /// <typeparam name="TEntryPoint">The application entry point type.</typeparam>
    /// <param name="factory">The web application factory.</param>
    /// <param name="remoteIpAddress">The client address every request from this client carries.</param>
    /// <param name="options">
    /// The base address, redirect, and cookie handling. Defaults to
    /// <see cref="WebApplicationFactory{TEntryPoint}.ClientOptions"/>, the options
    /// <see cref="WebApplicationFactory{TEntryPoint}.CreateClient()"/> uses.
    /// </param>
    /// <returns>The client. Dispose it when the test ends.</returns>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="factory"/> or <paramref name="remoteIpAddress"/> is <see langword="null"/>.
    /// </exception>
    public static HttpClient CreateClient<TEntryPoint>(
        this WebApplicationFactory<TEntryPoint> factory,
        IPAddress remoteIpAddress,
        WebApplicationFactoryClientOptions? options = null
    )
        where TEntryPoint : class
    {
        Argument.IsNotNull(factory);
        Argument.IsNotNull(remoteIpAddress);

        options ??= factory.ClientOptions;

        // The same handler chain WebApplicationFactory builds for CreateClient(options), over a server handler that
        // stamps the address on each request's HttpContext before the application pipeline runs.
        var handler = factory.Server.CreateHandler(context => context.Connection.RemoteIpAddress = remoteIpAddress);

#pragma warning disable CA2000 // Each handler is owned by the one that wraps it, and the outermost by the returned client
        if (options.HandleCookies)
        {
            handler = new CookieContainerHandler { InnerHandler = handler };
        }

        if (options.AllowAutoRedirect)
        {
            handler = new RedirectHandler(options.MaxAutomaticRedirections) { InnerHandler = handler };
        }
#pragma warning restore CA2000

        return new HttpClient(handler) { BaseAddress = options.BaseAddress };
    }

    /// <summary>
    /// Validates the composition of the application's host without starting it, as
    /// <see cref="HostCompositionValidator" /> does, after its entry point has configured the pipeline.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The host is a new one derived from <paramref name="factory"/>, so the factory's own <c>ConfigureWebHost</c> and
    /// <c>CreateHost</c> overrides apply, and <paramref name="factory"/> keeps its server. The entry point runs up to the
    /// start, so <c>UseHeadless()</c> and <c>MapHeadlessEndpoints()</c> are checked. No hosted service starts, the server
    /// never listens, and no resource is probed. The start is then aborted with <see cref="HostAbortedException"/>, so
    /// code after the host's start in <c>CreateHost</c> or the entry point cannot use the host.
    /// </para>
    /// <para>
    /// Passing <paramref name="scopedServiceTypes"/> or <paramref name="validateScope"/> turns off
    /// <c>ValidateOnBuild</c> for the derived host and removes its hosted services, so a registration that no named root
    /// needs may be incomplete. Without them the application's own service provider settings apply.
    /// </para>
    /// <para>
    /// <paramref name="factory"/> keeps a reference to each derived factory until it is disposed, as
    /// <c>WithWebHostBuilder</c> does. Checks that only need the entry point can use the static overload, which disposes
    /// its own factory.
    /// </para>
    /// </remarks>
    /// <typeparam name="TEntryPoint">The application entry point type.</typeparam>
    /// <param name="factory">The web application factory.</param>
    /// <param name="scopedServiceTypes">The services to resolve in a temporary scope.</param>
    /// <param name="validateScope">A callback that resolves what it needs from that scope, run after the types.</param>
    /// <param name="cancellationToken">The token that cancels the validation.</param>
    /// <returns>A task that completes when every check has passed.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="factory"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="scopedServiceTypes"/> contains a <see langword="null"/> element.
    /// </exception>
    /// <exception cref="Microsoft.Extensions.Options.OptionsValidationException">
    /// An option validated on start is invalid.
    /// </exception>
    /// <exception cref="Headless.Hosting.StartupValidationException">Two or more startup validators failed.</exception>
    /// <exception cref="InvalidOperationException">
    /// The entry point never started its host, or a single check or selected service failed with it.
    /// </exception>
    public static async Task ValidateCompositionAsync<TEntryPoint>(
        this WebApplicationFactory<TEntryPoint> factory,
        IReadOnlyCollection<Type>? scopedServiceTypes = null,
        Func<IServiceProvider, CancellationToken, Task>? validateScope = null,
        CancellationToken cancellationToken = default
    )
        where TEntryPoint : class
    {
        Argument.IsNotNull(factory);

        if (scopedServiceTypes is not null)
        {
            Argument.HasNoNulls(scopedServiceTypes);
        }

        // Before deriving: the factory keeps every derived factory until it is disposed.
        cancellationToken.ThrowIfCancellationRequested();

        var isPartialGraph = scopedServiceTypes is { Count: > 0 } || validateScope is not null;
        var gate = new CompositionValidationGate(scopedServiceTypes, validateScope, cancellationToken);

        var derived = factory.WithWebHostBuilder(builder =>
        {
            // Runs after the application's own registrations, so the gate is the lifetime the host resolves.
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IHostLifetime>();
                services.AddSingleton<IHostLifetime>(provider => new CompositionValidationHostLifetime(provider, gate));

                if (isPartialGraph)
                {
                    // An entry point such as RunHeadlessAsync constructs every hosted service before the start, and
                    // one that no named root needs may not be constructible.
                    services.RemoveAll<IHostedService>();
                }
            });

            if (isPartialGraph)
            {
                // Replaces what the application set, such as AddHeadless turning on ValidateOnBuild.
                builder.UseDefaultServiceProvider(options =>
                {
                    options.ValidateScopes = true;
                    options.ValidateOnBuild = false;
                });
            }
        });

        try
        {
            await using (derived.ConfigureAwait(false))
            {
                try
                {
                    // Creating the server blocks its thread until the entry point reaches the start.
                    await Task.Run(derived.StartServer, cancellationToken).ConfigureAwait(false);
                }
#pragma warning disable ERP022, CA1031 // False positive: the aborted start leaves the factory a disposed host, and the gate already holds the verdict.
                catch (Exception) when (gate.IsReached) { }
#pragma warning restore ERP022, CA1031
            }
        }
        finally
        {
            // A host built with CreateHostBuilder is never assigned to the factory when its start aborts, so nothing else
            // disposes its services. Disposing a provider twice does nothing.
            if (gate.Services is IAsyncDisposable disposable)
            {
                await disposable.DisposeAsync().ConfigureAwait(false);
            }
            else
            {
                (gate.Services as IDisposable)?.Dispose();
            }
        }

        if (!gate.IsReached)
        {
            throw new InvalidOperationException(
                $"The entry point of {typeof(TEntryPoint).Name} never started its host, so nothing was validated."
            );
        }

        gate.Failure?.Throw();
    }

    /// <summary>
    /// Validates the composition of the application's host without starting it, using a new factory it disposes.
    /// </summary>
    /// <typeparam name="TEntryPoint">The application entry point type.</typeparam>
    /// <param name="configure">Changes to the host, such as test services or settings.</param>
    /// <param name="scopedServiceTypes">The services to resolve in a temporary scope.</param>
    /// <param name="validateScope">A callback that resolves what it needs from that scope, run after the types.</param>
    /// <param name="cancellationToken">The token that cancels the validation.</param>
    /// <returns>A task that completes when every check has passed.</returns>
    /// <remarks>It behaves as the extension method on an existing factory does.</remarks>
    public static async Task ValidateCompositionAsync<TEntryPoint>(
        Action<IWebHostBuilder>? configure = null,
        IReadOnlyCollection<Type>? scopedServiceTypes = null,
        Func<IServiceProvider, CancellationToken, Task>? validateScope = null,
        CancellationToken cancellationToken = default
    )
        where TEntryPoint : class
    {
        var root = new WebApplicationFactory<TEntryPoint>();

        await using (root.ConfigureAwait(false))
        {
            var factory = configure is null ? root : root.WithWebHostBuilder(configure);

            await factory
                .ValidateCompositionAsync(scopedServiceTypes, validateScope, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private sealed class CompositionValidationGate(
        IReadOnlyCollection<Type>? scopedServiceTypes,
        Func<IServiceProvider, CancellationToken, Task>? validateScope,
        CancellationToken cancellationToken
    )
    {
        public bool IsReached { get; private set; }

        public ExceptionDispatchInfo? Failure { get; private set; }

        public IServiceProvider? Services { get; private set; }

        public async Task RunAsync(IServiceProvider services, CancellationToken startCancellationToken)
        {
            Services = services;

            using var linked = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken,
                startCancellationToken
            );

            try
            {
                await HostCompositionValidator
                    .ValidateAsync(services, scopedServiceTypes, validateScope, linked.Token)
                    .ConfigureAwait(false);
            }
#pragma warning disable CA1031 // False positive: the failure crosses the entry point's thread and is rethrown to the caller.
            catch (Exception exception)
            {
                Failure = ExceptionDispatchInfo.Capture(exception);
            }
#pragma warning restore CA1031

            IsReached = true;
        }
    }

    // The host awaits its lifetime before it validates options or starts any hosted service, so failing here keeps the
    // whole start from happening. HostAbortedException is the one WebApplicationFactory treats as a deliberate stop.
    private sealed class CompositionValidationHostLifetime(IServiceProvider services, CompositionValidationGate gate)
        : IHostLifetime
    {
        public async Task WaitForStartAsync(CancellationToken cancellationToken)
        {
            await gate.RunAsync(services, cancellationToken).ConfigureAwait(false);

            throw new HostAbortedException();
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
