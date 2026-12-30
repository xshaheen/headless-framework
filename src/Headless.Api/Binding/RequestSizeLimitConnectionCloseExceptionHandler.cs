// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Primitives;

namespace Headless.Api;

/// <summary>
/// Announces <c>Connection: close</c> on HTTP/1.1 (and HTTP/1.0 keep-alive) 413 responses after
/// <c>ExceptionHandlerMiddleware</c> clears the response, and handles nothing itself.
/// </summary>
/// <remarks>
/// <see cref="RequestSizeLimitMatcherPolicy"/> rejects an over-limit declared <c>Content-Length</c> before Kestrel
/// reads the body, so Kestrel leaves keep-alive enabled. Running ahead of app-registered handlers ensures the header is
/// set even when <see cref="HeadlessApiExceptionHandler"/> is not registered or an earlier handler handles the 413.
/// </remarks>
internal sealed class RequestSizeLimitConnectionCloseExceptionHandler : IExceptionHandler
{
    private static readonly char[] _CommaSeparator = [','];

    /// <summary>
    /// Registers the handler ahead of app-registered <see cref="IExceptionHandler"/> implementations (and immediately
    /// after <see cref="RequestCultureSeedExceptionHandler"/> when present). A second call is a no-op.
    /// </summary>
    public static void Register(IServiceCollection services)
    {
        var insertIndex = 0;

        for (var i = 0; i < services.Count; i++)
        {
            var descriptor = services[i];
            if (descriptor.IsKeyedService || descriptor.ServiceType != typeof(IExceptionHandler))
            {
                continue;
            }

            if (descriptor.ImplementationType == typeof(RequestSizeLimitConnectionCloseExceptionHandler))
            {
                return;
            }

            if (descriptor.ImplementationType == typeof(RequestCultureSeedExceptionHandler))
            {
                insertIndex = i + 1;
            }
        }

        services.Insert(
            insertIndex,
            ServiceDescriptor.Singleton<IExceptionHandler, RequestSizeLimitConnectionCloseExceptionHandler>()
        );
    }

    public ValueTask<bool> TryHandleAsync(
        HttpContext httpContext,
        Exception exception,
        CancellationToken cancellationToken
    )
    {
        if (exception is BadHttpRequestException { StatusCode: StatusCodes.Status413PayloadTooLarge })
        {
            Apply(httpContext);
        }

        return ValueTask.FromResult(false);
    }

    /// <summary>
    /// Sets <c>Connection: close</c> when the protocol is HTTP/1.1 or HTTP/1.0 with <c>Connection: keep-alive</c>.
    /// Omits <c>Connection</c> on HTTP/2 and HTTP/3, where RFC 9113/9114 forbid connection-specific headers.
    /// </summary>
    internal static void Apply(HttpContext httpContext)
    {
        if (httpContext.Response.HasStarted)
        {
            return;
        }

        var protocol = httpContext.Request.Protocol;

        if (
            HttpProtocol.IsHttp11(protocol)
            || (HttpProtocol.IsHttp10(protocol) && _RequestsKeepAlive(httpContext.Request.Headers.Connection))
        )
        {
            httpContext.Response.Headers.Connection = "close";
        }
    }

    private static bool _RequestsKeepAlive(StringValues connection)
    {
        foreach (var header in connection)
        {
            if (header is null)
            {
                continue;
            }

            foreach (var segment in new StringTokenizer(header, _CommaSeparator))
            {
                if (segment.Trim().Equals("keep-alive", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return false;
    }
}
