// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Buffers;
using System.ComponentModel;
using System.Net.Http.Headers;
using System.Reflection;
using FluentValidation;
using FluentValidation.Resources;
using Headless.Api;
using Headless.Api.Security;
using Headless.Api.ServiceDefaults.Internal;
using Headless.AuditLog;
using Headless.Checks;
using Headless.Context;
using Headless.Hosting;
using Headless.Http;
using Headless.IO;
using Headless.Logging;
using Headless.MultiTenancy;
using Headless.OpenApi;
using Headless.Security;
using Headless.Serializer;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Validation;
using OpenTelemetry;
using OpenTelemetry.Instrumentation.AspNetCore;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using HttpJsonOptions = Microsoft.AspNetCore.Http.Json.JsonOptions;
using MvcJsonOptions = Microsoft.AspNetCore.Mvc.JsonOptions;

namespace Headless.Api.ServiceDefaults;

public static class SetupApi
{
    private const string _HeadlessWildcardSourceName = "Headless.*";

    // Published by every MemoryCache that tracks statistics, the credential and user-agent caches included.
    private const string _MemoryCacheMeterName = "Microsoft.Extensions.Caching.Memory.MemoryCache";

    // ASP.NET Core has no HeaderNames or IHeaderDictionary member for this header.
    private const string _ReferrerPolicyHeader = "Referrer-Policy";

    // A lock rather than a flag swap: a concurrent caller must not return until the first call has finished applying
    // the defaults, or it builds a host whose validators still use the stock messages and cascade mode.
    private static readonly Lock _GlobalSettingsLock = new();
    private static bool _globalSettingsConfigured;

    /// <summary>
    /// Applies one-time process-wide defaults: regex timeout, FluentValidation cascade mode, and the Headless Arabic
    /// (<c>ar</c>) and Egyptian Arabic (<c>ar-EG</c>) wording of FluentValidation's built-in messages. Idempotent —
    /// subsequent calls are no-ops, and a call made while another is applying the defaults returns once they are in
    /// place.
    /// </summary>
    public static void ConfigureGlobalSettings()
    {
        lock (_GlobalSettingsLock)
        {
            if (_globalSettingsConfigured)
            {
                return;
            }

            AppDomain.CurrentDomain.SetData("REGEX_DEFAULT_MATCH_TIMEOUT", TimeSpan.FromSeconds(1));
            ValidatorOptions.Global.LanguageManager.Enabled = true;

            // A consumer may have installed its own ILanguageManager; only the stock manager type can take
            // translations.
            if (ValidatorOptions.Global.LanguageManager is LanguageManager languageManager)
            {
                languageManager.AddHeadlessArabicTranslations();
                languageManager.AddHeadlessEgyptianArabicTranslations();
            }

            ValidatorOptions.Global.DefaultRuleLevelCascadeMode = CascadeMode.Stop;
            _globalSettingsConfigured = true;
        }
    }

    /// <summary>
    /// Resets the global-settings guard so the next <see cref="ConfigureGlobalSettings"/> call re-applies all defaults.
    /// Intended for unit tests only — never call this in production code.
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    internal static void ResetForTesting()
    {
        lock (_GlobalSettingsLock)
        {
            _globalSettingsConfigured = false;
        }
    }

    extension(WebApplicationBuilder builder)
    {
        /// <summary>
        /// Registers all Headless service defaults (OpenTelemetry, OpenAPI, HttpClient, service discovery,
        /// problem details, multi-tenancy stubs, etc.). Field encryption and blind indexes are opt-in: call
        /// <c>AddHeadlessEncryption(...)</c> when the app uses them.
        /// </summary>
        /// <param name="configureServices">Optional callback to tune <see cref="HeadlessServiceDefaultsOptions"/> before registration.</param>
        /// <returns><paramref name="builder"/> for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="builder"/> is <see langword="null"/>.</exception>
        public WebApplicationBuilder AddHeadless(Action<HeadlessServiceDefaultsOptions>? configureServices = null)
        {
            Argument.IsNotNull(builder);

            return builder._AddApiCore(configureServices);
        }

        private WebApplicationBuilder _AddApiCore(Action<HeadlessServiceDefaultsOptions>? configureServices)
        {
            ConfigureGlobalSettings();

            var options = new HeadlessServiceDefaultsOptions();
            configureServices?.Invoke(options);

            if (options.Validation.ValidateServiceProviderOnStartup)
            {
                builder.Host.UseDefaultServiceProvider(serviceProviderOptions =>
                {
                    serviceProviderOptions.ValidateOnBuild = true;
                    serviceProviderOptions.ValidateScopes = true;
                });
            }

            var startupState = new HeadlessStartupState();
            builder.Services.TryAddSingleton(options);
            builder.Services.TryAddSingleton(startupState);
            builder.Services.TryAddSingleton<IStatusCodesRewriterCalledNotifier>(
                _ => new StatusCodesRewriterCalledNotifier(startupState)
            );
            builder.Services.AddStartupValidator<HeadlessServiceDefaultsStartupValidator>();

            // The Headless console profile and enrichment, with the request's user, account, correlation ID, client IP,
            // and selected headers on every entry written inside a request.
            builder.AddHeadlessLogging(options.Logging);
            builder.Services.AddLogEnricher<RequestLogEnricher>();

            // Classified values are erased, and declared credential paths replaced, in every log, HTTP logging record,
            // and request span. A later AddHeadlessRedaction(setup => setup.UseHmac(...)) adds a key without undoing this.
            builder.Services.AddHeadlessRequestLogRedaction();

            // Core API primitives
            builder.Services.AddEndpointsApiExplorer();
            builder.Services.AddHttpContextAccessor();
            builder.Services.AddResilienceEnricher();
            builder.Services.AddHeadlessJsonService();
            builder.Services.AddHeadlessTimeService();
            builder.Services.AddHeadlessApiResponseCompression();
            builder.Services.AddHeadlessProblemDetails();
            builder.Services.AddStatusCodesRewriterMiddleware();
            builder.Services.ConfigureHeadlessDefaultApi();

            if (options.Antiforgery.Enabled)
            {
                builder.Services.AddHeadlessAntiforgery();
            }

            builder.Services.AddValidation();
            builder.Services.PostConfigure<ValidationOptions>(IdleValidationResolver.Wrap);
            // With a localizer factory registered, ASP.NET Core asks ValidationOptions.LocalizerProvider for each
            // DataAnnotations message, which is where the Arabic wording of the built-in messages is supplied.
            builder.Services.AddLocalization();
            builder.Services.PostConfigure<ValidationOptions>(HeadlessDataAnnotationsLocalization.Configure);

            if (options.EnumNaming is { } enumNaming)
            {
                builder.Services.AddHeadlessEnumNaming(enumNaming.Policy, enumNaming.Storage);
            }

            builder.Services.AddRequestBinding();
            builder
                .Services.AddOptions<MvcJsonOptions>()
                .Configure<IServiceProvider>(
                    static (jsonOptions, services) =>
                        JsonConstants.ConfigureWebJsonOptions(
                            jsonOptions.JsonSerializerOptions,
                            services.GetService<EnumNaming>()
                        )
                );
            builder
                .Services.AddOptions<HttpJsonOptions>()
                .Configure<IServiceProvider>(
                    static (jsonOptions, services) =>
                        JsonConstants.ConfigureWebJsonOptions(
                            jsonOptions.SerializerOptions,
                            services.GetService<EnumNaming>()
                        )
                );

            builder.Services.AddHeadlessGuidGenerator();
            builder.Services.AddHeadlessHostIdentity();
            builder.Services.TryAddSingleton<IEnumLocaleAccessor, DefaultEnumLocaleAccessor>();
            builder.Services.TryAddSingleton<ICancellationTokenProvider, HttpContextCancellationTokenProvider>();

            builder.Services.TryAddSingleton<IPasswordGenerator, PasswordGenerator>();
            builder.Services.TryAddSingleton<IMimeTypeProvider, MimeTypeProvider>();
            builder.Services.TryAddSingleton<IContentTypeProvider, ExtendedFileExtensionContentTypeProvider>();

            builder.Services.TryAddSingleton<IClaimsPrincipalFactory, ClaimsPrincipalFactory>();

            builder.Services.TryAddSingleton<ICurrentLocale, CurrentCultureCurrentLocale>();
            builder.Services.TryAddSingleton<ICurrentPrincipalAccessor, HttpContextCurrentPrincipalAccessor>();
            // EF and relational audit-log storage register NullCurrentUser as a fallback for hosts without HTTP; a
            // web host replaces it here whichever ran first, and a consumer-supplied ICurrentUser is kept.
            builder.Services.AddOrReplaceFallbackSingleton<ICurrentUser, NullCurrentUser, HttpCurrentUser>();
            builder.Services.TryAddSingleton<ICurrentStampActor, CurrentStampActor>();
            builder.Services.TryAddSingleton<ICurrentTimeZone, LocalCurrentTimeZone>();
            builder.Services.TryAddSingleton<ICurrentTenantAccessor>(AsyncLocalCurrentTenantAccessor.Instance);
            // Removes NullCurrentTenant fallback; preserves consumer-supplied ICurrentTenant.
            builder.Services.AddOrReplaceFallbackSingleton<ICurrentTenant, NullCurrentTenant, CurrentTenant>();
            builder.Services.TryAddSingleton<IUserAgentParser>(NullUserAgentParser.Instance);
            builder.Services.TryAddSingleton<IWebClientInfoProvider, HttpWebClientInfoProvider>();
            // Audit entries record the request's client IP and user agent when the writer leaves them unset.
            builder.Services.TryAddSingleton<IAuditClientInfoProvider, WebClientAuditClientInfoProvider>();

            builder.Services.TryAddScoped<IRequestContext, HttpRequestContext>();
            builder.Services.TryAddScoped<IAbsoluteUrlFactory, HttpAbsoluteUrlFactory>();

            // Aspire-style service defaults (OpenTelemetry, OpenAPI, service discovery, HttpClient resilience)
            builder._ConfigureOpenTelemetry(options);

            if (options.OpenApi.Enabled)
            {
                var documentNames = options.OpenApi.SurfaceDocumentNames
                    ?? builder.Services.FreezeHeadlessApiSurfaces();
                var configureOpenApi = options.OpenApi.ConfigureOpenApi;
                if (documentNames.Count > 0)
                {
                    builder.Services.AddHeadlessApiSurfaceDocuments(
                        documentNames,
                        configureOpenApi is null ? null : (openApi, _) => configureOpenApi(openApi)
                    );
                }
                else
                {
                    builder.Services.AddHeadlessOpenApi(configure: configureOpenApi);
                }
            }

            if (options.HttpClient.UseServiceDiscovery)
            {
                builder.Services.AddServiceDiscovery();
            }

            builder.Services.ConfigureHttpClientDefaults(http =>
            {
                if (options.HttpClient.UseStandardResilienceHandler)
                {
                    http.AddStandardResilienceHandler();
                }

                if (options.HttpClient.UseServiceDiscovery)
                {
                    http.AddServiceDiscovery();
                }

                if (options.HttpClient.AddApplicationUserAgent)
                {
                    http.ConfigureHttpClient(
                        (serviceProvider, client) =>
                        {
                            var hostIdentity = serviceProvider.GetRequiredService<IHostIdentityAccessor>();
                            var buildAccessor = serviceProvider.GetRequiredService<IBuildInformationAccessor>();
                            var productName = _SanitizeHttpToken(hostIdentity.ApplicationName) ?? "Headless";
                            var productVersion = _SanitizeHttpToken(buildAccessor.GetVersion());
                            client.DefaultRequestHeaders.UserAgent.Add(
                                new ProductInfoHeaderValue(productName, productVersion)
                            );
                        }
                    );
                }
            });

            return builder;
        }

        private WebApplicationBuilder _ConfigureOpenTelemetry(HeadlessServiceDefaultsOptions options)
        {
            if (!options.OpenTelemetry.Enabled)
            {
                return builder;
            }

            builder.Logging.AddOpenTelemetry(logging =>
            {
                logging.IncludeFormattedMessage = true;
                logging.IncludeScopes = true;
                // The tenant attribute comes from AddHeadlessLogging's enrichment, which every provider sees.
                options.OpenTelemetry.ConfigureLogging?.Invoke(logging);
            });

            builder
                .Services.AddOptions<AspNetCoreTraceInstrumentationOptions>()
                .Configure<IServiceProvider>(
                    (instrumentation, serviceProvider) =>
                    {
                        var otel = options.OpenTelemetry;
                        instrumentation.EnableAspNetCoreSignalRSupport = true;

                        // The instrumentation would record the raw exception, and an exception event's tags cannot be
                        // rewritten afterwards, so the event is recorded here with its message and rendered text
                        // masked instead. EnrichWithException runs whether or not RecordException is set.
                        instrumentation.RecordException = false;

                        if (otel.RecordException)
                        {
                            var masker = serviceProvider.GetService<ILogTextMasker>();
                            instrumentation.EnrichWithException = (activity, exception) =>
                            {
                                if (masker is null)
                                {
                                    activity.AddException(exception);
                                }
                                else
                                {
                                    masker.RecordException(activity, exception);
                                }
                            };
                        }

                        // Capture otel by reference so MapHeadlessEndpoints() can replace
                        // SkipOperationalEndpointFunc with a delegate built from the actual
                        // configured paths before any requests start flowing.
                        instrumentation.Filter = otel.Filter ?? (context => !otel.SkipOperationalEndpointFunc(context));

                        // Request scopes are disposed before response enrichment. Capture the host snapshot.
                        var registry = serviceProvider.GetService<ApiSurfaceRegistry>();
                        if (registry is not null)
                        {
                            instrumentation.EnrichWithHttpResponse = (activity, response) =>
                            {
                                var context = response.HttpContext;
                                var endpoint = context.GetEndpoint();
                                var metadata = endpoint?.Metadata.GetMetadata<IApiSurfaceMetadata>();
                                activity.SetTag(
                                    "headless.api.surface.name",
                                    metadata is not null ? registry.GetRequiredSurface(metadata.SurfaceName).SurfaceName
                                        : endpoint is null ? "unknown"
                                        : "unclassified"
                                );
                            };
                        }

                        // User hook runs LAST so it can override Filter, add enrichers, etc.
                        otel.ConfigureAspNetCoreInstrumentation?.Invoke(instrumentation);
                    }
                );

            var openTelemetry = builder
                .Services.AddOpenTelemetry()
                .ConfigureResource(resource =>
                {
                    var name = Environment.GetEnvironmentVariable("OTEL_SERVICE_NAME");

                    if (string.IsNullOrWhiteSpace(name))
                    {
                        name = builder.Environment.ApplicationName;
                    }

                    var version = Assembly.GetEntryAssembly()?.GetName().Version?.ToString() ?? "unknown";
                    resource.AddService(name, serviceVersion: version);
                })
                .WithMetrics(metrics =>
                {
                    metrics
                        .AddAspNetCoreInstrumentation()
                        .AddHttpClientInstrumentation()
                        .AddRuntimeInstrumentation()
                        .AddMeter(builder.Environment.ApplicationName, builder.Environment.ApplicationName + ".*")
                        .AddMeter(_HeadlessWildcardSourceName)
                        .AddMeter(_MemoryCacheMeterName);

                    options.OpenTelemetry.ConfigureMetrics?.Invoke(metrics);
                })
                .WithTracing(tracing =>
                {
                    tracing
                        // The app's own sources are conventionally named after it ("Shop.Api.Orders"), so the wildcard
                        // picks them up without an AddSource per feature, as Headless.* does for the framework's.
                        .AddSource(builder.Environment.ApplicationName, builder.Environment.ApplicationName + ".*")
                        .AddAspNetCoreInstrumentation()
                        .AddHttpClientInstrumentation()
                        .AddSource(_HeadlessWildcardSourceName)
                        .AddProcessor(sp => new TenantActivityProcessor(
                            sp.GetRequiredService<ICurrentTenant>(),
                            sp.GetRequiredService<IOptions<TenantTelemetryOptions>>().Value
                        ))
                        // Before the user hook and UseOtlpExporter, so no exporter sees a declared credential path
                        // or a masked shape in a failure's status description or exception tags.
                        .AddHeadlessLogPathRedaction()
                        .AddHeadlessTextRedaction();

                    options.OpenTelemetry.ConfigureTracing?.Invoke(tracing);
                });

            var useOtlpExporter =
                options.OpenTelemetry.UseOtlpExporterWhenEndpointConfigured
                && !string.IsNullOrWhiteSpace(builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"]);

            if (useOtlpExporter)
            {
                openTelemetry.UseOtlpExporter();
            }

            return builder;
        }
    }

    /// <summary>
    /// Applies the default Headless API middleware pipeline in the correct order. Idempotent — subsequent
    /// calls on the same <paramref name="app"/> instance are no-ops.
    /// </summary>
    /// <param name="app">The <see cref="WebApplication"/> to configure.</param>
    /// <param name="configure">
    /// Optional callback to tune <see cref="HeadlessApiDefaultsOptions"/>, for example to drop a step.
    /// </param>
    /// <returns><paramref name="app"/> for chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="app"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException">
    /// <c>UseCloudflareProxy()</c> ran first and <see cref="HeadlessApiDefaultsOptions.UseForwardedHeaders"/> is still
    /// <see langword="true"/>.
    /// </exception>
    /// <remarks>
    /// <para>
    /// The steps run in a fixed order as the outer block of the pipeline: forwarded headers, response compression,
    /// the status-codes rewriter, the exception handler, HTTPS redirection, HSTS, the no-cache
    /// header, and the security headers (<c>X-Content-Type-Options</c>, <c>Referrer-Policy</c>, and
    /// <c>X-Frame-Options</c>, each only when the response does not set it). HTTPS redirection and HSTS never run in
    /// the Development or Test environment. Call it first,
    /// then add the application's own middleware (CORS, authentication, authorization, endpoints) after it.
    /// </para>
    /// <para>
    /// Must be called before the application starts for startup validation to pass when
    /// <see cref="HeadlessServiceDefaultsValidationOptions.RequireUseHeadless"/> is <see langword="true"/> (the default).
    /// </para>
    /// </remarks>
    public static WebApplication UseHeadless(
        this WebApplication app,
        Action<HeadlessApiDefaultsOptions>? configure = null
    )
    {
        Argument.IsNotNull(app);

        var applicationBuilder = (IApplicationBuilder)app;

        if (applicationBuilder.Properties.ContainsKey(HeadlessApiDefaultsOptions.AppliedKey))
        {
            return app;
        }

        var options = new HeadlessApiDefaultsOptions();
        configure?.Invoke(options);

        // Two passes over the forwarded headers would let a client's own X-Forwarded-For entry pass as the peer
        // address the Cloudflare proxy step already verified.
        if (
            options.UseForwardedHeaders
            && applicationBuilder.Properties.ContainsKey(HeadlessApiPipelineKeys.CloudflareProxyApplied)
        )
        {
            throw new InvalidOperationException(
                "UseCloudflareProxy() already resolves the client address and scheme, so UseHeadless() must not run its "
                    + "forwarded-headers step after it. Call app.UseCloudflareProxy() first, then "
                    + "app.UseHeadless(options => options.UseForwardedHeaders = false)."
            );
        }

        applicationBuilder.Properties[HeadlessApiDefaultsOptions.AppliedKey] = true;

        // Development and Test hosts usually serve plain HTTP (local Kestrel, TestServer); redirecting them breaks
        // clients, and HSTS would pin HTTPS for a shared local host name in the browser.
        var enforceHttps = !app.Environment.IsDevelopmentOrTest();

        // A fixed order: each step runs outside the ones after it, so it sees the request first and the response
        // last. Forwarded headers come first so every later step sees the client's scheme, host, and IP; compression
        // wraps everything that writes a body; the error steps wrap the rest.
        if (options.UseForwardedHeaders)
        {
            _UseForwardedHeaders(app, options);
        }

        if (options.UseResponseCompression)
        {
            app.UseResponseCompression();
        }

        if (options.UseStatusCodePages)
        {
            app.UseStatusCodesRewriter();
        }

        if (options.UseExceptionHandler)
        {
            _UseExceptionHandler(app, options);

            // A Minimal API endpoint answers a buffered form over its buffer limit with a bare 400 instead of throwing;
            // this hands it to the handler above as the 413 every other form limit gets.
            app.UseMiddleware<BufferedFormLimitMiddleware>();

            // A Minimal API binding failure must reach the handler: a bare 400 hides a form over its limits. Only now can
            // it be thrown safely, since without this middleware it reaches the server, which closes the connection.
            // ASP.NET Core reads the option at the first Map* call, after this one.
            app.Services.GetRequiredService<IOptions<RouteHandlerOptions>>().Value.ThrowOnBadRequest = true;
        }

        if (options.UseHttpsRedirection && enforceHttps)
        {
            app.UseHttpsRedirection();
        }

        if (options.UseHsts && enforceHttps)
        {
            app.UseHsts();
        }

        if (options.SetNoCacheWhenMissingCacheHeaders)
        {
            app.UseNoCacheWhenMissingCacheHeaders();
        }

        if (options.UseSecurityHeaders)
        {
            app.Use(_AddSecurityHeaders);
        }

        if (app.Services.GetService<HeadlessStartupState>() is { } startupState)
        {
            startupState.UseHeadlessCalled = true;
        }

        return app;
    }

    private static void _UseForwardedHeaders(IApplicationBuilder app, HeadlessApiDefaultsOptions options)
    {
        // Start from the app's configured options so its KnownProxies, KnownIPNetworks, and ForwardLimit apply here;
        // a fresh instance would silently drop them and push the app into adding a second forwarded-headers pass.
        var forwardedHeadersOptions = app
            .ApplicationServices.GetRequiredService<IOptions<ForwardedHeadersOptions>>()
            .Value;

        // Applied here rather than as options configuration, so an app's Configure<ForwardedHeadersOptions> wins
        // whether it runs before or after AddHeadless. An app that wants no forwarded headers turns the step off.
        if (forwardedHeadersOptions.ForwardedHeaders == ForwardedHeaders.None)
        {
            forwardedHeadersOptions.ForwardedHeaders =
                ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto | ForwardedHeaders.XForwardedHost;
        }

        if (options.TrustForwardedHeadersFromAnyProxy)
        {
            forwardedHeadersOptions.KnownIPNetworks.Clear();
            forwardedHeadersOptions.KnownProxies.Clear();
        }

        options.ConfigureForwardedHeaders?.Invoke(forwardedHeadersOptions);
        app.UseForwardedHeaders(forwardedHeadersOptions);
    }

    private static Task _AddSecurityHeaders(HttpContext context, RequestDelegate next)
    {
        // Added when the response starts rather than now, so a header the endpoint sets wins, and the headers still
        // reach an error response after the exception handler has cleared the response.
        context.Response.OnStarting(
            static state =>
            {
                var headers = ((HttpContext)state).Response.Headers;

                if (headers.XContentTypeOptions.Count is 0)
                {
                    headers.XContentTypeOptions = "nosniff";
                }

                if (headers[_ReferrerPolicyHeader].Count is 0)
                {
                    headers[_ReferrerPolicyHeader] = "strict-origin-when-cross-origin";
                }

                if (headers.XFrameOptions.Count is 0)
                {
                    headers.XFrameOptions = "SAMEORIGIN";
                }

                return Task.CompletedTask;
            },
            context
        );

        return next(context);
    }

    private static void _UseExceptionHandler(IApplicationBuilder app, HeadlessApiDefaultsOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.ExceptionHandlerPath))
        {
            app.UseExceptionHandler();
        }
        else
        {
            // ASP.NET Core's path overload builds fresh options and ignores the configured ones, so they are built here
            // the same way while preserving configured options (including diagnostics callback, 404 allowance, and
            // status-code selection).
            var configured = app.ApplicationServices.GetRequiredService<IOptions<ExceptionHandlerOptions>>().Value;
            app.UseExceptionHandler(
                new ExceptionHandlerOptions
                {
                    ExceptionHandlingPath = new PathString(options.ExceptionHandlerPath),
                    CreateScopeForErrors = options.CreateScopeForErrors,
                    ExceptionHandler = configured.ExceptionHandler,
                    AllowStatusCode404Response = configured.AllowStatusCode404Response,
                    StatusCodeSelector = configured.StatusCodeSelector,
                    SuppressDiagnosticsCallback = configured.SuppressDiagnosticsCallback,
                }
            );
        }
    }

    // RFC 9110 §5.6.2 token characters for ProductInfoHeaderValue; collapses invalid runs into '-' and trims edges
    // so human-readable assembly titles or versions never throw FormatException when creating an HttpClient.
    private static string? _SanitizeHttpToken(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        if (Headless.Validators.HttpTokenValidator.IsValid(value))
        {
            return value;
        }

        const string tokenPunctuation = "!#$%&'*+-.^_`|~";
        var builder = new StringBuilder(value.Length);
        var lastWasDash = false;

        foreach (var ch in value)
        {
            if (char.IsAsciiLetterOrDigit(ch) || tokenPunctuation.Contains(ch, StringComparison.Ordinal))
            {
                builder.Append(ch);
                lastWasDash = ch == '-';
            }
            else if (builder.Length > 0 && !lastWasDash)
            {
                builder.Append('-');
                lastWasDash = true;
            }
        }

        while (builder.Length > 0 && builder[^1] == '-')
        {
            builder.Length--;
        }

        return builder.Length > 0 ? builder.ToString() : null;
    }

    /// <summary>
    /// Maps the default Headless API operational and convention endpoints (health, alive, OpenAPI, static assets).
    /// The health and alive endpoints are never rate limited, by a global limiter or an endpoint policy.
    /// Idempotent — subsequent calls on the same <paramref name="app"/> instance are no-ops.
    /// </summary>
    /// <param name="app">The <see cref="WebApplication"/> to configure.</param>
    /// <param name="configure">
    /// Optional callback to tune <see cref="HeadlessApiDefaultEndpointOptions"/> — endpoint paths,
    /// route names, anonymous access, OpenAPI inclusion, and liveness tag.
    /// </param>
    /// <returns><paramref name="app"/> for chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="app"/> is <see langword="null"/>.</exception>
    /// <remarks>
    /// Must be called before the application starts for startup validation to pass when
    /// <see cref="HeadlessServiceDefaultsValidationOptions.RequireMapHeadlessEndpoints"/> is <see langword="true"/> (the default).
    /// This call also updates the OpenTelemetry tracing filter with the actual configured health and alive paths,
    /// so it should run after all <c>AddHeadless</c> configuration is complete.
    /// </remarks>
    public static WebApplication MapHeadlessEndpoints(
        this WebApplication app,
        Action<HeadlessApiDefaultEndpointOptions>? configure = null
    )
    {
        Argument.IsNotNull(app);

        var applicationBuilder = (IApplicationBuilder)app;

        if (applicationBuilder.Properties.ContainsKey(HeadlessApiDefaultEndpointOptions.AppliedKey))
        {
            return app;
        }

        var options = new HeadlessApiDefaultEndpointOptions();
        configure?.Invoke(options);

        applicationBuilder.Properties[HeadlessApiDefaultEndpointOptions.AppliedKey] = true;

        var serviceOptions = app.Services.GetService<HeadlessServiceDefaultsOptions>();

        // Publish the configured operational paths to the default OTel tracing filter, so consumer
        // overrides (e.g. options.HealthPath = "/healthz") are excluded from traces. The delegate is
        // replaced atomically here; no mutable fields are read after the tracing provider captures
        // its snapshot.
        serviceOptions?.OpenTelemetry.SkipOperationalEndpointFunc =
            HeadlessServiceDefaultsOpenTelemetryOptions.BuildSkipFunc(
                healthPath: options.HealthPath,
                alivePath: options.AlivePath,
                healthMapped: options.MapHealthEndpoint,
                aliveMapped: options.MapAliveEndpoint
            );

        if (options.MapHealthEndpoint)
        {
            var healthChecks = app.MapHealthChecks(
                options.HealthPath,
                new HealthCheckOptions { ResponseWriter = options.HealthResponseWriter }
            );

            _ConfigureOperationalEndpoint(healthChecks, options.HealthEndpointName, options);
        }

        if (options.MapAliveEndpoint)
        {
            var aliveCheck = app.MapHealthChecks(
                options.AlivePath,
                new HealthCheckOptions { Predicate = registration => registration.Tags.Contains(options.AliveTag) }
            );

            _ConfigureOperationalEndpoint(aliveCheck, options.AliveEndpointName, options);
        }

        if (serviceOptions?.StaticAssets.Enabled is true && _StaticWebAssetsManifestExists(app))
        {
            app.MapStaticAssets();
        }

        if (serviceOptions?.OpenApi.Enabled is true)
        {
            var openApi = app.MapOpenApi(serviceOptions.OpenApi.RoutePattern);

            if (serviceOptions.OpenApi.CacheDocument)
            {
                openApi.CacheOutput();
            }
        }

        if (app.Services.GetService<HeadlessStartupState>() is { } mapStartupState)
        {
            mapStartupState.MapHeadlessEndpointsCalled = true;
        }

        return app;
    }

    private static void _ConfigureOperationalEndpoint(
        IEndpointConventionBuilder endpoint,
        string name,
        HeadlessApiDefaultEndpointOptions options
    )
    {
        if (!string.IsNullOrWhiteSpace(name))
        {
            endpoint.WithName(name);
        }

        // Probes arrive from a few orchestrator addresses at a steady rate, so an IP-partitioned global limiter would
        // eventually reject one and take a healthy instance out of rotation. The metadata also skips the global limiter.
        endpoint.DisableRateLimiting();

        if (options.ExcludeFromDescription)
        {
            endpoint.ExcludeFromDescription();
        }

        if (options.AllowAnonymous)
        {
            endpoint.AllowAnonymous();
        }
    }

    private static bool _StaticWebAssetsManifestExists(WebApplication app)
    {
        var environment = app.Services.GetRequiredService<IWebHostEnvironment>();
        var staticAssetsManifestPath = $"{environment.ApplicationName}.staticwebassets.endpoints.json";

        if (!Path.IsPathRooted(staticAssetsManifestPath))
        {
            staticAssetsManifestPath = Path.Combine(AppContext.BaseDirectory, staticAssetsManifestPath);
        }

        return File.Exists(staticAssetsManifestPath);
    }

    internal static async Task WriteHealthReportAsync(HttpContext context, HealthReport report)
    {
        // Serialize into a buffer first so that a serialization fault cannot emit a partial body
        // to load-balancer pollers. Headers are set only after the buffer is ready.
        var buffer = new ArrayBufferWriter<byte>();

        try
        {
            await using var writer = new Utf8JsonWriter(buffer);
            writer.WriteStartObject();
            writer.WriteString("status", report.Status.ToString());
            writer.WriteStartObject("results");

            foreach (var (name, entry) in report.Entries)
            {
                writer.WriteStartObject(name);
                writer.WriteString("status", entry.Status.ToString());

                if (entry.Description is not null)
                {
                    writer.WriteString("description", entry.Description);
                }

                writer.WriteEndObject();
            }

            writer.WriteEndObject();
            writer.WriteEndObject();
            // Flush to the in-memory buffer (no I/O cancellation needed here).
            await writer.FlushAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // Serialization failed before any bytes reached the client — set 500 and bail.
            // Abort the connection so the client sees a clean error rather than a partial body.
            context.Response.StatusCode = StatusCodes.Status500InternalServerError;
            _ = ex; // observed; see comment above

            return;
        }

        context.Response.ContentType = ContentTypes.Applications.Json;
        context.Response.ContentLength = buffer.WrittenCount;

        // Copy to the response body. Client disconnect here is expected and non-fatal, so we use
        // CancellationToken.None to avoid propagating RequestAborted as a 500.
        await context.Response.Body.WriteAsync(buffer.WrittenMemory, CancellationToken.None).ConfigureAwait(false);
    }
}
