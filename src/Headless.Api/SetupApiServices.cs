// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.IO.Compression;
using System.Text.Json;
using Headless.Checks;
using Headless.Hosting;
using Headless.Http;
using Headless.MultiTenancy;
using Headless.Serializer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.HttpsPolicy;
using Microsoft.AspNetCore.ResponseCompression;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;

namespace Headless.Api;

/// <summary>
/// Extension members on <see cref="IServiceCollection"/> for registering core Headless API
/// infrastructure — JSON serialization, time services, ProblemDetails, compression, and common
/// Kestrel / routing / form defaults.
/// </summary>
public static class SetupApiServices
{
    extension(IServiceCollection services)
    {
        /// <summary>
        /// Registers the Headless JSON stack: <see cref="IJsonOptionsProvider"/> (default options),
        /// <see cref="IJsonSerializer"/> (System.Text.Json), and the <see cref="ITextSerializer"/>
        /// and <see cref="ISerializer"/> adapters that delegate to it.
        /// All registrations are guarded with <c>TryAddSingleton</c> so consumers can supply their
        /// own implementations before calling this method.
        /// </summary>
        /// <returns>The same service collection.</returns>
        public IServiceCollection AddHeadlessJsonService()
        {
            services.TryAddSingleton<IJsonOptionsProvider>(sp => new DefaultJsonOptionsProvider(
                sp.GetService<EnumNaming>()
            ));
            services.TryAddSingleton<IJsonSerializer>(sp => new SystemJsonSerializer(
                sp.GetRequiredService<IJsonOptionsProvider>()
            ));
            services.TryAddSingleton<ITextSerializer>(x => x.GetRequiredService<IJsonSerializer>());
            services.TryAddSingleton<ISerializer>(x => x.GetRequiredService<IJsonSerializer>());

            return services;
        }

        /// <summary>
        /// Registers the Headless time stack: <see cref="TimeProvider.System"/> and
        /// <see cref="ITimezoneProvider"/> (TzConvert-backed).
        /// All registrations are guarded with <c>TryAddSingleton</c>.
        /// </summary>
        /// <returns>The same service collection.</returns>
        public IServiceCollection AddHeadlessTimeService()
        {
            services.TryAddSingleton(TimeProvider.System);
            services.TryAddSingleton<ITimezoneProvider, TzConvertTimezoneProvider>();

            return services;
        }

        /// <summary>
        /// Registers <see cref="IProblemDetailsCreator"/>, a no-op <see cref="IErrorDescriptionLocalizer"/>
        /// (register your own before or after this call to localize application error codes), ASP.NET Core's
        /// <see cref="Microsoft.AspNetCore.Http.IProblemDetailsService"/> with a
        /// <c>CustomizeProblemDetails</c> hook that normalizes the response through the creator, and
        /// <see cref="HeadlessApiExceptionHandler"/> as a singleton
        /// <see cref="Microsoft.AspNetCore.Diagnostics.IExceptionHandler"/>. Every registered
        /// <see cref="Microsoft.AspNetCore.Diagnostics.IExceptionHandler"/>, the application's own included whether
        /// registered before or after this call, runs inside the culture the request negotiated, unless it was
        /// inserted ahead of every other handler after this call.
        /// </summary>
        /// <remarks>
        /// The exception handler maps the following exception types to HTTP status codes:
        /// <list type="bullet">
        /// <item><description>Any exception that carries an error (<see cref="Headless.Primitives.IHasError"/>: <see cref="Headless.Primitives.ErrorException"/> and the types derived from it, and a distributed lock's wait timeout) → the response the error gets when a handler returns it: 401, 403, 404, 409, 412, 422, 429, or 503, and for a <see cref="Headless.Primitives.CustomError"/> its mapped status, else 409</description></item>
        /// <item><description><see cref="Headless.Primitives.VersionMismatchException"/> → 412 with <c>g:precondition_failed</c> instead of its 409 when the endpoint's <c>If-Match</c> check accepted the request's tag (an <see cref="IIfMatchContext"/> set by hand does not count)</description></item>
        /// <item><description><see cref="IfMatchRequiredException"/> → 428 with <c>g:if_match_required</c></description></item>
        /// <item><description><see cref="IfMatchInvalidException"/> → 400 with <c>g:if_match_invalid</c></description></item>
        /// <item><description><c>FluentValidation.ValidationException</c> → 422</description></item>
        /// <item><description><c>Microsoft.EntityFrameworkCore.DbUpdateConcurrencyException</c> (matched by name) → 412 with <c>g:precondition_failed</c> when the endpoint's <c>If-Match</c> check accepted the request's tag (an <see cref="IIfMatchContext"/> set by hand does not count), else 409 with <c>g:concurrency_failure</c></description></item>
        /// <item><description>A deadlock or serialization failure (<see cref="RelationalFaults.IsConcurrencyConflict"/>, unique violations aside) → 409 with <c>g:concurrency_failure</c>, with or without an <c>If-Match</c> tag</description></item>
        /// <item><description><c>Microsoft.EntityFrameworkCore.DbUpdateException</c> (matched by name) caused by a PostgreSQL, SQL Server, or SQLite unique-constraint violation → 409 with <c>g:unique_violation</c></description></item>
        /// <item><description><see cref="TimeoutException"/> → 503 without <c>Retry-After</c> (a server-side wait ran out, not a slow client)</description></item>
        /// <item><description>A database driver's timeout (<see cref="RelationalFaults.IsClientTimeout"/>) → 503 without <c>Retry-After</c></description></item>
        /// <item><description><see cref="NotImplementedException"/> → 501</description></item>
        /// <item><description><see cref="Microsoft.AspNetCore.Http.BadHttpRequestException"/> → its <c>StatusCode</c> (400 for an unbindable body, 413 for an oversized one), or 413 when it wraps a form over its <see cref="FormOptions"/> limits</description></item>
        /// <item><description><see cref="InvalidDataException"/> thrown by ASP.NET Core's form reader for a form over its <see cref="FormOptions"/> limits → 413 (one the application throws is left to the next handler)</description></item>
        /// <item><description>Client-cancelled (<see cref="OperationCanceledException"/> with <c>RequestAborted</c>) → 499</description></item>
        /// </list>
        /// All other exceptions return <see langword="false"/> and are left to subsequent handlers.
        /// <para>
        /// A client whose <c>Accept</c> header refuses JSON gets the same status and headers without the problem body, so
        /// the application's error page, when it has one, renders with that status.
        /// </para>
        /// <para>
        /// Every problem response written through <see cref="Microsoft.AspNetCore.Http.IProblemDetailsService"/>,
        /// <c>Results.Problem</c>, or the MVC problem results adds <c>Accept-Language</c> to its <c>Vary</c> header,
        /// whatever the request's <c>Accept</c> header, because the body follows the request culture.
        /// </para>
        /// <para>
        /// Once <c>UseHeadless</c> adds the exception handler middleware, it also turns on
        /// <see cref="RouteHandlerOptions.ThrowOnBadRequest"/> in every environment, so a Minimal API binding failure
        /// reaches the handler instead of ending as a bare 400. To keep ASP.NET Core's bare status codes, set it back to
        /// <see langword="false"/> on the resolved options after <c>UseHeadless</c>; a <c>Configure</c> call is
        /// overwritten. Without that step (no <c>UseHeadless</c>, or its exception handler step off) ASP.NET Core's
        /// default stays, because a thrown binding failure needs that middleware.
        /// </para>
        /// </remarks>
        /// <returns>The same service collection.</returns>
        public IServiceCollection AddHeadlessProblemDetails()
        {
            services.TryAddSingleton<IErrorDescriptionLocalizer>(NullErrorDescriptionLocalizer.Instance);
            services.TryAddSingleton<IProblemDetailsCreator, ProblemDetailsCreator>();
            services.AddProblemDetails();

            // Resolve IProblemDetailsCreator from request services so consumer replacements are
            // honored at write time instead of capturing the default singleton at options-build time.
            // Guarded against duplicate registration so AddHeadless() + AddHeadlessProblemDetails(cfg) appends once.
            if (!services.IsAdded<ProblemDetailsCustomizationRegistrationMarker>())
            {
                services.AddSingleton(new ProblemDetailsCustomizationRegistrationMarker());
                services.Configure<Microsoft.AspNetCore.Http.ProblemDetailsOptions>(options =>
                {
                    options.CustomizeProblemDetails += context =>
                    {
                        // Status-code pages and the exception handler's fallback write here after request
                        // localization has unwound, so the default detail needs the request culture re-applied.
                        using var cultureScope = RequestCultureScope.Enter(context.HttpContext);
                        var creator = context.HttpContext.RequestServices.GetRequiredService<IProblemDetailsCreator>();

                        // Since ASP.NET Core 11 (dotnet/aspnetcore#66519) a Minimal API body that fails to parse is answered
                        // here with a validation problem carrying the JsonException message under errors["$"]. It is the
                        // same unbindable body that ThrowOnBadRequest answers with bad-request, and the parser message
                        // names types and properties, so it gets the bad-request problem instead.
                        if (
                            context.Exception is JsonException
                            && context.ProblemDetails.Status == StatusCodes.Status400BadRequest
                        )
                        {
                            context.ProblemDetails = creator.BadRequest();

                            // The writer fills in the type before it calls this hook, so a problem that replaces the one
                            // it prepared has to bring its own.
                            context.ProblemDetails.Type ??= HeadlessProblemDetailsConstants.Types.BadRequest;
                        }

                        creator.Normalize(context.ProblemDetails);

                        // The body is in the request culture, so a shared cache must key it by the language asked for.
                        // MVC problem results invoke this hook directly rather than through the service, so it stamps too.
                        ResponseVary.Append(context.HttpContext.Response, HeaderNames.AcceptLanguage);

                        // A body written for an exception can carry its text (the developer exception page writes the
                        // message and the full ToString()), so it is masked like the exception's log entry.
                        if (
                            context.Exception is not null
                            && context.HttpContext.RequestServices.GetService<ILogTextMasker>() is { } masker
                        )
                        {
                            ProblemDetailsExceptionText.Mask(context.ProblemDetails, masker);
                        }
                    };
                });
            }

            // Single IExceptionHandler covers framework-known exceptions (tenancy, conflict, If-Match, validation,
            // not-found, EF concurrency, timeout, not-implemented, unreadable request, cancellation) for MVC actions,
            // Minimal-API endpoints, middleware, hosted services, and hubs. ASP.NET Core's
            // AddExceptionHandler<T>() uses plain AddSingleton which is not idempotent; using
            // TryAddEnumerable directly collapses duplicate registrations to a single descriptor.
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IExceptionHandler, HeadlessApiExceptionHandler>());

            // The exception handler middleware runs every handler after request localization has unwound, so a
            // handler placed first re-applies the request culture for the app's own handlers, wherever they were
            // registered.
            RequestCultureSeedExceptionHandler.Register(services);

            // The handler leaves a client that takes no JSON to the application's error page. The failure is answered all
            // the same, so it must not reach the error log for the client's Accept header alone.
            services.TryAddEnumerable(
                ServiceDescriptor.Singleton<
                    IPostConfigureOptions<ExceptionHandlerOptions>,
                    AnsweredFailureDiagnostics
                >()
            );

            // The hook above runs only when a writer accepts the request; a client that does not accept JSON gets the
            // body from Results.Problem's or the exception handler's own fallback, which still asks this service first.
            if (!services.IsAdded<AcceptLanguageVaryProblemDetailsService.RegistrationMarker>())
            {
                services.AddSingleton(new AcceptLanguageVaryProblemDetailsService.RegistrationMarker());
                services.TryDecorateWith<
                    Microsoft.AspNetCore.Http.IProblemDetailsService,
                    AcceptLanguageVaryProblemDetailsService
                >();
            }

            return services;
        }

        /// <summary>
        /// Registers the problem-details services and maps the application's own exceptions and
        /// <see cref="Headless.Primitives.CustomError"/> types to statuses.
        /// </summary>
        /// <remarks>
        /// Safe to call alongside <c>AddHeadless()</c>, which registers the same services: the mappings from every
        /// call add up.
        /// </remarks>
        /// <param name="configure">Registers the mappings.</param>
        /// <returns>The service collection, for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="configure"/> is <see langword="null"/>.</exception>
        public IServiceCollection AddHeadlessProblemDetails(Action<HeadlessProblemDetailsOptions> configure)
        {
            Argument.IsNotNull(configure);

            services.AddHeadlessProblemDetails();
            services.Configure(configure);

            return services;
        }

        /// <summary>
        /// Adds response compression with Zstandard, Brotli, and Gzip providers at their fastest level, preferred in
        /// that order when the client accepts several equally, and extends the default MIME-type list with
        /// <c>application/problem+json</c>, <c>image/svg+xml</c>, and <c>image/x-icon</c>.
        /// </summary>
        /// <returns>The same service collection.</returns>
        public IServiceCollection AddHeadlessApiResponseCompression()
        {
            services
                .AddResponseCompression(options =>
                {
                    options.MimeTypes = ResponseCompressionDefaults.MimeTypes.Concat([
                        ContentTypes.Applications.ProblemJson,
                        ContentTypes.Images.SvgXml,
                        ContentTypes.Images.Icon,
                    ]);

                    // Between encodings the client weights equally, the first provider wins.
                    options.Providers.Add<ZstandardCompressionProvider>();
                    options.Providers.Add<BrotliCompressionProvider>();
                    options.Providers.Add<GzipCompressionProvider>();
                })
                // Quality 1 is what CompressionLevel.Fastest means for Zstandard, whose options take no level.
                .Configure<ZstandardCompressionProviderOptions>(options =>
                    options.CompressionOptions = new ZstandardCompressionOptions { Quality = 1 }
                )
                .Configure<BrotliCompressionProviderOptions>(options => options.Level = CompressionLevel.Fastest)
                .Configure<GzipCompressionProviderOptions>(options => options.Level = CompressionLevel.Fastest);

            return services;
        }

        /// <summary>
        /// Applies Headless-standard defaults to Kestrel, routing, form options, and HSTS:
        /// <list type="bullet">
        /// <item><description>Kestrel: no <c>Server</c> header, 30 MB request body limit, 40-header max.</description></item>
        /// <item><description>Health check: a self-check tagged with <paramref name="aliveTag"/> for liveness probes.</description></item>
        /// <item><description>Routing: lowercase URLs, no trailing slash.</description></item>
        /// <item><description>Form: 4 MB value limit, 16 KB multipart-headers limit, 30 MB multipart-body limit.</description></item>
        /// <item><description>HSTS: 365-day max-age, subdomain inclusion, preload enabled.</description></item>
        /// </list>
        /// </summary>
        /// <param name="aliveTag">Tag applied to the self health check (used by liveness probes). Defaults to <c>live</c>.</param>
        /// <returns>The same service collection.</returns>
        public IServiceCollection ConfigureHeadlessDefaultApi(string aliveTag = "live")
        {
            services.Configure<KestrelServerOptions>(options =>
            {
                options.AddServerHeader = false;
                options.Limits.MaxRequestBodySize = 1024 * 1024 * 30; // 30MB
                options.Limits.MaxRequestHeaderCount = 40;
            });

            services.AddHealthChecks().AddCheck("self", () => HealthCheckResult.Healthy(), tags: [aliveTag]);

            services.Configure<RouteOptions>(options =>
            {
                options.LowercaseUrls = true;
                options.AppendTrailingSlash = false;
            });

            services.Configure<FormOptions>(options =>
            {
                options.ValueLengthLimit = 1024 * 1024 * 4; // 4MB
                options.MultipartHeadersLengthLimit = 1024 * 16; // 16KB
                options.MultipartBodyLengthLimit = 1024 * 1024 * 30; // 30 MB
            });

            /*
             * Configures the Strict-Transport-Security HTTP header on responses. This HTTP header is only relevant if you are
             * using TLS. It ensures that content is loaded over HTTPS and refuses to connect in case of certificate errors and
             * warnings. See https://developer.mozilla.org/en-US/docs/Web/Security/HTTP_strict_transport_security and
             * http://www.troyhunt.com/2015/06/understanding-http-strict-transport.html
             * Note: Including subdomains and a minimum maxage of 18 weeks is required for preloading.
             * Note: You can refer to the following article to clear the HSTS cache in your browser
             * http://classically.me/blogs/how-clear-hsts-settings-major-browsers.
             */
            services.Configure<HstsOptions>(options =>
            {
                // Preload the HSTS HTTP header for better security. See https://hstspreload.org/
                options.IncludeSubDomains = true;
                options.Preload = true;
                options.MaxAge = TimeSpan.FromDays(365);
            });

            return services;
        }
    }

    private sealed class ProblemDetailsCustomizationRegistrationMarker;
}
