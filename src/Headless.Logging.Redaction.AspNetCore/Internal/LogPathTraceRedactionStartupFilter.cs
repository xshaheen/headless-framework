// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;

namespace Headless.Logging.Internal;

/// <summary>
/// Replaces a declared credential path and every query value in the request span's tags as the first middleware, so
/// the server span is redacted whether or not the app's tracer provider runs <c>AddHeadlessLogPathRedaction</c>.
/// </summary>
internal sealed class LogPathTraceRedactionStartupFilter(IEnumerable<ILogPathRedactor> redactors) : IStartupFilter
{
    private readonly ILogPathRedactor[] _redactors = [.. redactors];

    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next)
    {
        return app =>
        {
            app.Use(
                (context, nextMiddleware) =>
                {
                    _Redact(context);

                    return nextMiddleware(context);
                }
            );

            next(app);
        };
    }

    private void _Redact(HttpContext context)
    {
        var serverActivity = context.Features.Get<IHttpActivityFeature>()?.Activity;

        if (serverActivity is not null)
        {
            _Redact(serverActivity, context.Request);
        }

        // The OpenTelemetry instrumentation exports a sibling of the server activity, and sets the tags on it, when
        // the incoming trace context does not match the one ASP.NET Core extracted.
        if (Activity.Current is { } current && !ReferenceEquals(current, serverActivity))
        {
            _Redact(current, context.Request);
        }
    }

    private void _Redact(Activity activity, HttpRequest request)
    {
        LogPathTags.RedactQuery(activity);

        if (request.Path.Value is { } path && ILogPathRedactor.TryRedactAny(_redactors, path, out var redactedPath))
        {
            // Matches how ASP.NET Core and the OpenTelemetry instrumentation build url.path.
            var raw = request.PathBase.Add(request.Path).ToString();
            LogPathTags.Replace(activity, raw, request.PathBase + redactedPath);
        }
    }
}
