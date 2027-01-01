// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics.Metrics;
using System.Net;
using Headless.Checks;
using Headless.Http.Resilience;
using Headless.PushNotifications.WebPush;
using Headless.PushNotifications.WebPush.Internal;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Http.Resilience;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Polly;
using Polly.Timeout;

namespace Headless.PushNotifications;

/// <summary>
/// Extension members for selecting standard Web Push (VAPID / RFC 8291 / RFC 8030) as the default (unkeyed)
/// push-notification provider on <see cref="HeadlessPushNotificationsSetupBuilder"/>. Named instances are
/// configured through <see cref="SetupWebPushNotificationsNamed"/>.
/// </summary>
/// <remarks>
/// <para>
/// Each instance owns its options, its VAPID token cache, and its own HTTP client and resilience pipeline.
/// The default HTTP loggers are removed so subscription endpoints (which are capability URLs) are never logged.
/// </para>
/// <para>
/// The default resilience pipeline retries transient push-service faults (HTTP 429, HTTP 5xx, transport errors,
/// and attempt timeouts) up to twice with exponential backoff and jitter, honoring <c>Retry-After</c> headers.
/// Pass <c>configureResilience</c> to override it.
/// </para>
/// </remarks>
public static class SetupWebPushNotifications
{
    internal const string HttpClientName = "Headless:WebPush";

    // Longest Retry-After delay waited in-process; longer delays return RateLimited/Transient immediately so callers
    // can schedule a later retry instead of stalling into TotalRequestTimeout and becoming Unknown.
    internal static readonly TimeSpan MaxRetryAfter = TimeSpan.FromSeconds(5);

    // Worst case under defaults: 3 attempts of 10s plus 2 waits of at most MaxRetryAfter = 40s.
    private static readonly TimeSpan _TotalRequestTimeout = TimeSpan.FromSeconds(45);

    extension(HeadlessPushNotificationsSetupBuilder setup)
    {
        /// <summary>
        /// Selects Web Push, binding and validating <see cref="WebPushOptions"/> from the
        /// <see cref="WebPushOptions.SectionPath"/> (<c>Headless:PushNotifications:WebPush</c>) configuration
        /// section.
        /// </summary>
        /// <returns>The same builder, for chaining.</returns>
        public HeadlessPushNotificationsSetupBuilder UseWebPush()
        {
            setup.RegisterDefaultProvider(services =>
                AddWebPushCore(
                    services,
                    name: null,
                    static (s, n) =>
                        s.Configure<WebPushOptions, WebPushOptionsValidator>(WebPushOptions.SectionPath, n),
                    configureClient: null,
                    configureResilience: null
                )
            );

            return setup;
        }

        /// <summary>Selects Web Push, binding and validating <see cref="WebPushOptions"/> from configuration.</summary>
        /// <param name="configuration">Configuration section containing <see cref="WebPushOptions"/> values.</param>
        /// <param name="configureClient">Optional delegate to further configure the underlying <see cref="HttpClient"/>.</param>
        /// <param name="configureResilience">Optional delegate to override the default resilience pipeline.</param>
        /// <returns>The same builder, for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="configuration"/> is <see langword="null"/>.</exception>
        public HeadlessPushNotificationsSetupBuilder UseWebPush(
            IConfiguration configuration,
            Action<HttpClient>? configureClient = null,
            Action<HttpStandardResilienceOptions>? configureResilience = null
        )
        {
            Argument.IsNotNull(configuration);

            setup.RegisterDefaultProvider(services =>
                AddWebPushCore(
                    services,
                    name: null,
                    (s, n) => s.Configure<WebPushOptions, WebPushOptionsValidator>(configuration, n),
                    configureClient,
                    configureResilience
                )
            );

            return setup;
        }

        /// <summary>Selects Web Push, configuring <see cref="WebPushOptions"/> via a delegate.</summary>
        /// <param name="configure">Delegate that populates the options.</param>
        /// <param name="configureClient">Optional delegate to further configure the underlying <see cref="HttpClient"/>.</param>
        /// <param name="configureResilience">Optional delegate to override the default resilience pipeline.</param>
        /// <returns>The same builder, for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="configure"/> is <see langword="null"/>.</exception>
        public HeadlessPushNotificationsSetupBuilder UseWebPush(
            Action<WebPushOptions> configure,
            Action<HttpClient>? configureClient = null,
            Action<HttpStandardResilienceOptions>? configureResilience = null
        )
        {
            Argument.IsNotNull(configure);

            setup.RegisterDefaultProvider(services =>
                AddWebPushCore(
                    services,
                    name: null,
                    (s, n) => s.Configure<WebPushOptions, WebPushOptionsValidator>(configure, n),
                    configureClient,
                    configureResilience
                )
            );

            return setup;
        }

        /// <summary>Selects Web Push, configuring <see cref="WebPushOptions"/> with access to the service provider.</summary>
        /// <param name="configure">Delegate that populates the options, with access to the resolved service provider.</param>
        /// <param name="configureClient">Optional delegate to further configure the underlying <see cref="HttpClient"/>.</param>
        /// <param name="configureResilience">Optional delegate to override the default resilience pipeline.</param>
        /// <returns>The same builder, for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="configure"/> is <see langword="null"/>.</exception>
        public HeadlessPushNotificationsSetupBuilder UseWebPush(
            Action<WebPushOptions, IServiceProvider> configure,
            Action<HttpClient>? configureClient = null,
            Action<HttpStandardResilienceOptions>? configureResilience = null
        )
        {
            Argument.IsNotNull(configure);

            setup.RegisterDefaultProvider(services =>
                AddWebPushCore(
                    services,
                    name: null,
                    (s, n) => s.Configure<WebPushOptions, WebPushOptionsValidator>(configure, n),
                    configureClient,
                    configureResilience
                )
            );

            return setup;
        }

        /// <summary>Selects Web Push from a pre-built options instance (validated at startup).</summary>
        /// <param name="options">The options to copy.</param>
        /// <param name="configureClient">Optional delegate to further configure the underlying <see cref="HttpClient"/>.</param>
        /// <param name="configureResilience">Optional delegate to override the default resilience pipeline.</param>
        /// <returns>The same builder, for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="options"/> is <see langword="null"/>.</exception>
        public HeadlessPushNotificationsSetupBuilder UseWebPush(
            WebPushOptions options,
            Action<HttpClient>? configureClient = null,
            Action<HttpStandardResilienceOptions>? configureResilience = null
        )
        {
            Argument.IsNotNull(options);

            setup.RegisterDefaultProvider(services =>
                AddWebPushCore(services, name: null, CopyOptions(options), configureClient, configureResilience)
            );

            return setup;
        }
    }

    internal static string GetHttpClientName(string? name)
    {
        return name is null ? HttpClientName : $"{HttpClientName}:{name}";
    }

    internal static void AddWebPushCore(
        IServiceCollection services,
        string? name,
        Action<IServiceCollection, string?> configureOptions,
        Action<HttpClient>? configureClient,
        Action<HttpStandardResilienceOptions>? configureResilience,
        Func<IServiceProvider, HttpMessageHandler>? primaryHandlerFactory = null
    )
    {
        configureOptions(services, name);
        services.TryAddSingleton(TimeProvider.System);

        var httpClientName = GetHttpClientName(name);

        var clientBuilder = services
            .AddHttpClient(httpClientName, client => configureClient?.Invoke(client))
            .ConfigurePrimaryHttpMessageHandler(serviceProvider =>
                primaryHandlerFactory is not null
                    ? primaryHandlerFactory(serviceProvider)
                    : CreatePrimaryHandler(serviceProvider, name)
            )
            // PooledConnectionLifetime (15 min) already rotates DNS/connections on the primary handler; keeping the
            // handler lifetime infinite avoids 2-minute handler churn and repeated meter instrument creation.
            .SetHandlerLifetime(Timeout.InfiniteTimeSpan)
            // The factory's default loggers write the request URI, which is a push subscription capability URL.
            .RemoveAllLoggers()
            // Declaring Unsafe removes any host-wide default resilience handler first; _ConfigureResilience then
            // installs Web Push's explicit transient-fault retry policy (429, 5xx, transport errors, timeouts).
            .AddEffectResilienceHandler(OutboundEffect.Unsafe, configureResilience: options =>
                _ConfigureResilience(options, configureResilience)
            )
            // Runs inside the resilience handler so transport exception messages (which can contain the endpoint
            // capability URL) are sanitized before Polly logs retry attempts.
            .AddHttpMessageHandler(static () => new WebPushSanitizingHandler());

        _ = clientBuilder;

        if (name is null)
        {
            services.AddSingleton(static serviceProvider =>
                _CreateService(serviceProvider, HttpClientName, optionsName: null)
            );
            services.AddSingleton<IPushNotificationService>(static serviceProvider =>
                serviceProvider.GetRequiredService<WebPushNotificationService>()
            );

            return;
        }

        services.AddKeyedSingleton(name, (serviceProvider, _) => _CreateService(serviceProvider, httpClientName, name));
        services.AddKeyedSingleton<IPushNotificationService>(name, static (serviceProvider, key) =>
            serviceProvider.GetRequiredKeyedService<WebPushNotificationService>(key)
        );
    }

    internal static Action<IServiceCollection, string?> CopyOptions(WebPushOptions options)
    {
        return (services, name) =>
            services.Configure<WebPushOptions, WebPushOptionsValidator>(
                target =>
                {
                    target.Subject = options.Subject;
                    target.PublicKey = options.PublicKey;
                    target.PrivateKey = options.PrivateKey;
                    target.DefaultTimeToLive = options.DefaultTimeToLive;
                    target.DefaultUrgency = options.DefaultUrgency;
                    target.TokenLifetime = options.TokenLifetime;
                    target.MaxConcurrency = options.MaxConcurrency;
                    target.Proxy = options.Proxy;
                },
                name
            );
    }

    private static void _ConfigureResilience(
        HttpStandardResilienceOptions options,
        Action<HttpStandardResilienceOptions>? configureResilience
    )
    {
        options.Retry.MaxRetryAttempts = 2;
        options.Retry.MaxDelay = MaxRetryAfter;
        options.Retry.BackoffType = DelayBackoffType.Exponential;
        options.Retry.UseJitter = true;
        // Use a custom DelayGenerator instead of ShouldRetryAfterHeader so both gating and delay computation read
        // HTTP-date Retry-After headers relative to the response's Date header and never exceed MaxRetryAfter.
        options.Retry.ShouldRetryAfterHeader = false;
        options.Retry.DelayGenerator = static args => ValueTask.FromResult(_GetRetryAfterDelay(args.Outcome));
        options.Retry.ShouldHandle = static args => ValueTask.FromResult(_IsTransientFault(args.Outcome));
        options.TotalRequestTimeout.Timeout = _TotalRequestTimeout;

        // Web Push sends to multiple independent push-service origins (Google, Mozilla, Apple, etc.) through one
        // client, so a shared circuit breaker would trip healthy origins when one push service degrades. Disable it
        // by default while keeping transient retries; callers can re-enable via configureResilience.
        options.CircuitBreaker.ShouldHandle = static _ => ValueTask.FromResult(false);

        // Allow concurrent multicasts to queue for a slot instead of rejecting once the permit count is reached.
        options.RateLimiter.DefaultRateLimiterOptions.QueueLimit = 10_000;

        configureResilience?.Invoke(options);
    }

    private static bool _IsTransientFault(Outcome<HttpResponseMessage> outcome)
    {
        if (outcome.Exception is HttpRequestException or TimeoutRejectedException)
        {
            return true;
        }

        if (outcome.Exception is null && outcome.Result is { } response)
        {
            return !_ExceedsMaxRetryAfter(response)
                && (response.StatusCode == HttpStatusCode.TooManyRequests || (int)response.StatusCode >= 500);
        }

        return false;
    }

    private static bool _ExceedsMaxRetryAfter(HttpResponseMessage response)
    {
        return _TryGetRetryAfterDelay(response, out var delay) && delay > MaxRetryAfter;
    }

    private static TimeSpan? _GetRetryAfterDelay(Outcome<HttpResponseMessage> outcome)
    {
        if (
            outcome.Exception is null
            && outcome.Result is { } response
            && _TryGetRetryAfterDelay(response, out var delay)
            && delay > TimeSpan.Zero
        )
        {
            return delay <= MaxRetryAfter ? delay : MaxRetryAfter;
        }

        return null;
    }

    /// <summary>
    /// The wait a rejected response asks for, for a caller that retries later, or <see langword="null"/> when the header
    /// is missing, already past, or a date nothing in the response can measure.
    /// </summary>
    internal static TimeSpan? GetRetryAfter(HttpResponseMessage response)
    {
        return _TryGetRetryAfterDelay(response, out var delay) && delay > TimeSpan.Zero && delay < TimeSpan.MaxValue
            ? delay
            : null;
    }

    private static bool _TryGetRetryAfterDelay(HttpResponseMessage response, out TimeSpan delay)
    {
        var header = response.Headers.RetryAfter;

        if (header?.Delta is { } delta)
        {
            delay = delta;

            return true;
        }

        if (header?.Date is { } date)
        {
            // Measured against the response's own Date header so a skewed local clock cannot shorten or stretch the
            // wait. A date without a Date header is an unknown wait, which skips in-process retry.
            delay = response.Headers.Date is { } sentAt ? date - sentAt : TimeSpan.MaxValue;

            return true;
        }

        delay = default;

        return false;
    }

    internal static SocketsHttpHandler CreatePrimaryHandler(IServiceProvider serviceProvider, string? name)
    {
        var options = serviceProvider.GetRequiredService<IOptionsMonitor<WebPushOptions>>().Get(name);

        var handler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(15),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
            // Never follow redirects automatically: a redirect could drop to http:// or leak the VAPID header to
            // a different origin.
            AllowAutoRedirect = false,
            // Never share cookies across push subscriptions on the pooled handler.
            UseCookies = false,
            // Align with WebPushOptions.Proxy: null connects directly instead of implicitly adopting a system proxy.
            UseProxy = options.Proxy is not null,
            // Disable native System.Net.Http activity/header propagation and route HTTP metrics away from the
            // System.Net.Http meter so push endpoint capability URLs and hosts never reach HTTP telemetry.
            ActivityHeadersPropagator = null,
            MeterFactory = SuppressedHttpMeterFactory.Instance,
        };

        if (options.Proxy is not null)
        {
            handler.Proxy = options.Proxy;
        }
        else
        {
            // When connecting directly, validate DNS-resolved destination IPs against non-public ranges and dial the
            // validated IP directly so browser-supplied subscriptions cannot target internal hosts via DNS rebinding.
            handler.ConnectCallback = WebPushEndpointGuard.ConnectAsync;
        }

        return handler;
    }

    private static WebPushNotificationService _CreateService(
        IServiceProvider serviceProvider,
        string httpClientName,
        string? optionsName
    )
    {
        var timeProvider = serviceProvider.GetRequiredService<TimeProvider>();

        return new WebPushNotificationService(
            serviceProvider.GetRequiredService<IHttpClientFactory>(),
            httpClientName,
            serviceProvider.GetRequiredService<IOptionsMonitor<WebPushOptions>>(),
            optionsName,
            timeProvider,
            serviceProvider.GetRequiredService<ILogger<WebPushNotificationService>>()
        );
    }

    private sealed class WebPushSanitizingHandler : DelegatingHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            try
            {
                return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
            }
            catch (WebPushEndpointBlockedException)
            {
                // Non-retryable destination policy rejection; let it bypass Polly retries without wrapping.
                throw;
            }
            catch (HttpRequestException e)
            {
                if (WebPushEndpointGuard.FindBlockedException(e) is { } blocked)
                {
                    // SocketsHttpHandler can wrap ConnectCallback exceptions in HttpRequestException; unwrap so
                    // Polly does not retry a blocked destination and no endpoint hostname reaches retry logs.
                    throw blocked;
                }

                // Strip the transport exception message and inner exception before Polly telemetry sees it, so a
                // push endpoint capability URL cannot be written into resilience retry logs.
#pragma warning disable MA0054 // Intentional: dropping the inner exception prevents capability URLs from leaking through Polly logs.
                throw new HttpRequestException(
                    e.HttpRequestError,
                    $"Web Push transport failure ({e.HttpRequestError}).",
                    inner: null,
                    statusCode: e.StatusCode
                );
#pragma warning restore MA0054
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Preserve caller cancellation and token while stripping any inner exception or message that may
                // carry the push endpoint URL.
#pragma warning disable MA0054 // Intentional: dropping the inner exception prevents capability URLs from leaking through Polly logs or caller error logs.
                throw new OperationCanceledException("The Web Push request was canceled.", cancellationToken);
#pragma warning restore MA0054
            }
            catch (OperationCanceledException)
            {
                // Transport timeout (not caller cancellation): sanitize and surface as TimeoutRejectedException so
                // Polly retries it without logging the original exception text.
#pragma warning disable MA0054 // Intentional: dropping the inner exception prevents capability URLs from leaking through Polly logs.
                throw new TimeoutRejectedException("The Web Push request timed out.");
#pragma warning restore MA0054
            }
            catch (TimeoutRejectedException)
            {
#pragma warning disable MA0054 // Intentional: dropping the inner exception prevents capability URLs from leaking through Polly logs.
                throw new TimeoutRejectedException("The Web Push request timed out.");
#pragma warning restore MA0054
            }
        }
    }

    /// <summary>
    /// Isolates <see cref="SocketsHttpHandler"/>'s built-in HTTP client metrics from the <c>System.Net.Http</c>
    /// meter so push endpoint hosts (<c>server.address</c>) are never exported by default HTTP instrumentation.
    /// </summary>
    private sealed class SuppressedHttpMeterFactory : IMeterFactory
    {
        internal static readonly SuppressedHttpMeterFactory Instance = new();
        private static readonly Meter _Meter = _CreateDisposedMeter();

        public Meter Create(MeterOptions options)
        {
            return _Meter;
        }

        public void Dispose() { }

        private static Meter _CreateDisposedMeter()
        {
            // Disposing the shared meter once causes Meter.Create* calls to no-op on Instrument.Publish, preventing
            // both instrument accumulation across handler lifetimes and wildcard MeterListener exposure of server.address.
            var meter = new Meter("Headless.PushNotifications.WebPush.SuppressedHttp");
            meter.Dispose();

            return meter;
        }
    }
}

/// <summary>
/// Extension members for selecting standard Web Push for a named push-notification instance on
/// <see cref="HeadlessPushNotificationsInstanceBuilder"/>. The instance owns its own named options, VAPID token
/// cache, HTTP client, resilience pipeline, and keyed service.
/// </summary>
public static class SetupWebPushNotificationsNamed
{
    extension(HeadlessPushNotificationsInstanceBuilder instance)
    {
        /// <summary>
        /// Uses Web Push for this named instance, binding and validating <see cref="WebPushOptions"/> from the
        /// <c>Headless:PushNotifications:WebPush:{name}</c> configuration section. Named instances read only their
        /// own sub-section and never inherit values from the default section.
        /// </summary>
        /// <returns>The instance builder, for chaining.</returns>
        public HeadlessPushNotificationsInstanceBuilder UseWebPush()
        {
            var name = instance.Name;
            var sectionPath = ConfigurationPath.Combine(WebPushOptions.SectionPath, name);

            instance.RegisterProvider(services =>
                SetupWebPushNotifications.AddWebPushCore(
                    services,
                    name,
                    (s, n) => s.Configure<WebPushOptions, WebPushOptionsValidator>(sectionPath, n),
                    configureClient: null,
                    configureResilience: null
                )
            );

            return instance;
        }

        /// <summary>Uses Web Push for this named instance, binding and validating <see cref="WebPushOptions"/> from configuration.</summary>
        /// <param name="configuration">Configuration section containing <see cref="WebPushOptions"/> values.</param>
        /// <param name="configureClient">Optional delegate to further configure the underlying <see cref="HttpClient"/>.</param>
        /// <param name="configureResilience">Optional delegate to override the default resilience pipeline.</param>
        /// <returns>The instance builder, for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="configuration"/> is <see langword="null"/>.</exception>
        public HeadlessPushNotificationsInstanceBuilder UseWebPush(
            IConfiguration configuration,
            Action<HttpClient>? configureClient = null,
            Action<HttpStandardResilienceOptions>? configureResilience = null
        )
        {
            Argument.IsNotNull(configuration);

            var name = instance.Name;

            instance.RegisterProvider(services =>
                SetupWebPushNotifications.AddWebPushCore(
                    services,
                    name,
                    (s, n) => s.Configure<WebPushOptions, WebPushOptionsValidator>(configuration, n),
                    configureClient,
                    configureResilience
                )
            );

            return instance;
        }

        /// <summary>Uses Web Push for this named instance, configuring <see cref="WebPushOptions"/> via a delegate.</summary>
        /// <param name="configure">Delegate that populates the options.</param>
        /// <param name="configureClient">Optional delegate to further configure the underlying <see cref="HttpClient"/>.</param>
        /// <param name="configureResilience">Optional delegate to override the default resilience pipeline.</param>
        /// <returns>The instance builder, for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="configure"/> is <see langword="null"/>.</exception>
        public HeadlessPushNotificationsInstanceBuilder UseWebPush(
            Action<WebPushOptions> configure,
            Action<HttpClient>? configureClient = null,
            Action<HttpStandardResilienceOptions>? configureResilience = null
        )
        {
            Argument.IsNotNull(configure);

            var name = instance.Name;

            instance.RegisterProvider(services =>
                SetupWebPushNotifications.AddWebPushCore(
                    services,
                    name,
                    (s, n) => s.Configure<WebPushOptions, WebPushOptionsValidator>(configure, n),
                    configureClient,
                    configureResilience
                )
            );

            return instance;
        }

        /// <summary>Uses Web Push for this named instance, configuring <see cref="WebPushOptions"/> with access to the service provider.</summary>
        /// <param name="configure">Delegate that populates the options, with access to the resolved service provider.</param>
        /// <param name="configureClient">Optional delegate to further configure the underlying <see cref="HttpClient"/>.</param>
        /// <param name="configureResilience">Optional delegate to override the default resilience pipeline.</param>
        /// <returns>The instance builder, for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="configure"/> is <see langword="null"/>.</exception>
        public HeadlessPushNotificationsInstanceBuilder UseWebPush(
            Action<WebPushOptions, IServiceProvider> configure,
            Action<HttpClient>? configureClient = null,
            Action<HttpStandardResilienceOptions>? configureResilience = null
        )
        {
            Argument.IsNotNull(configure);

            var name = instance.Name;

            instance.RegisterProvider(services =>
                SetupWebPushNotifications.AddWebPushCore(
                    services,
                    name,
                    (s, n) => s.Configure<WebPushOptions, WebPushOptionsValidator>(configure, n),
                    configureClient,
                    configureResilience
                )
            );

            return instance;
        }

        /// <summary>Uses Web Push for this named instance from a pre-built options instance (validated at startup).</summary>
        /// <param name="options">The options to copy.</param>
        /// <param name="configureClient">Optional delegate to further configure the underlying <see cref="HttpClient"/>.</param>
        /// <param name="configureResilience">Optional delegate to override the default resilience pipeline.</param>
        /// <returns>The instance builder, for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="options"/> is <see langword="null"/>.</exception>
        public HeadlessPushNotificationsInstanceBuilder UseWebPush(
            WebPushOptions options,
            Action<HttpClient>? configureClient = null,
            Action<HttpStandardResilienceOptions>? configureResilience = null
        )
        {
            Argument.IsNotNull(options);

            var name = instance.Name;

            instance.RegisterProvider(services =>
                SetupWebPushNotifications.AddWebPushCore(
                    services,
                    name,
                    SetupWebPushNotifications.CopyOptions(options),
                    configureClient,
                    configureResilience
                )
            );

            return instance;
        }
    }
}
