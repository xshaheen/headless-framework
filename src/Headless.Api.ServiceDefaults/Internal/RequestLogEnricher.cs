// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Runtime.CompilerServices;
using System.Security.Claims;
using Headless.Api;
using Headless.Http;
using Headless.Logging;
using Headless.Logging.Internal;
using Headless.Primitives;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.Enrichment;

namespace Headless.Api.ServiceDefaults.Internal;

/// <summary>
/// Adds the current request's user, account, correlation ID, client IP, and selected request headers to every entry
/// written inside that request, on every provider.
/// </summary>
/// <remarks>
/// The headers do not change during a request, so they are read and sanitized once and cached per request in a
/// thread-safe <see cref="ConditionalWeakTable{TKey, TValue}"/> keyed by <see cref="HttpContext"/> rather than
/// mutating <see cref="HttpContext.Items"/>. The user, account, correlation ID, and client IP are read on each entry:
/// authentication sets the user after the first entries of a request are written, and the forwarded-headers middleware
/// rewrites the remote address after the "Request starting" entry. The correlation ID and headers are client-supplied,
/// so they pass through <see cref="LogSanitizer"/> and are cut to <see cref="HeadlessLoggingOptions.MaxHeaderLength"/>
/// characters. Values pass through the classified property names like any enrichment value. An entry whose own state
/// already has one of these keys, such as a <c>{UserId}</c> hole in its template, keeps its value and gets no second
/// key: a repeated key is invalid OTLP. The keys are never renamed instead, because log queries and the classified
/// property names match them.
/// </remarks>
internal sealed class RequestLogEnricher(IHttpContextAccessor contextAccessor, HeadlessLoggingOptions options)
    : ILogEnricher
{
    internal const string UserId = "UserId";
    internal const string AccountId = "AccountId";
    internal const string CorrelationId = "CorrelationId";
    internal const string ClientIp = "ClientIp";

    // Property names are the header name without dashes, so they are valid identifiers in every log query language.
    private static readonly (string Header, string Property)[] _LoggedHeaders =
    [
        (HttpHeaderNames.UserAgent, "UserAgent"),
        (HttpHeaderNames.ClientVersion, "XClientVersion"),
    ];

    // Instance-scoped so each host keeps its own header cache and MaxHeaderLength without mutating HttpContext.Items.
    private readonly ConditionalWeakTable<HttpContext, KeyValuePair<string, string>[]> _headerCache = [];

    public void Enrich(IEnrichmentTagCollector collector)
    {
        if (contextAccessor.HttpContext is not { } context)
        {
            return;
        }

        IRequestContext? requestContext = null;

        try
        {
            requestContext = context.RequestServices?.GetService<IRequestContext>();
        }
        catch (ObjectDisposedException)
        {
            // A scoped service logging during request-scope disposal runs while RequestServices is already disposed;
            // fall back to reading request-level state directly from HttpContext below.
        }

        UserId? userId;
        AccountId? accountId;
        string? correlationId;
        string? ip;

        if (requestContext is not null)
        {
            userId = requestContext.User.UserId;
            accountId = requestContext.User.AccountId;
            correlationId = requestContext.CorrelationId;
            ip = requestContext.WebClient.IpAddress;
        }
        else
        {
            var principal = context.User;
            var isAuthenticated = principal?.Identities.Any(static identity => identity.IsAuthenticated) == true;
            userId = isAuthenticated ? principal!.GetUserId() : null;
            accountId = isAuthenticated ? principal!.GetAccountId() : null;
            correlationId = context.GetCorrelationId();
            ip = context.GetIpAddress();
        }

        if (userId is not null && !LoggedEntry.HasProperty(UserId))
        {
            collector.Add(UserId, userId.ToString()!);
        }

        if (accountId is not null && !LoggedEntry.HasProperty(AccountId))
        {
            collector.Add(AccountId, accountId.ToString()!);
        }

        if (correlationId is { Length: > 0 } && !LoggedEntry.HasProperty(CorrelationId))
        {
            collector.Add(CorrelationId, _Sanitize(correlationId));
        }

        if (ip is { Length: > 0 } && !LoggedEntry.HasProperty(ClientIp))
        {
            collector.Add(ClientIp, ip);
        }

        foreach (var (name, value) in _Headers(context))
        {
            if (!LoggedEntry.HasProperty(name))
            {
                collector.Add(name, value);
            }
        }
    }

    private KeyValuePair<string, string>[] _Headers(HttpContext context)
    {
        return _headerCache.GetValue(context, _BuildHeaders);
    }

    private KeyValuePair<string, string>[] _BuildHeaders(HttpContext context)
    {
        List<KeyValuePair<string, string>> headers = [];

        foreach (var (header, property) in _LoggedHeaders)
        {
            if (context.Request.Headers.TryGetValue(header, out var raw) && raw.ToString() is { Length: > 0 } text)
            {
                headers.Add(new(property, _Sanitize(text)));
            }
        }

        return [.. headers];
    }

    private string _Sanitize(string value)
    {
        // Sanitize first, then cut with no suffix: LogSanitizer's own limit appends "...", which would make a field
        // longer than a MaxHeaderLength below 3. It strips every surrogate, so the cut cannot split a pair.
        var sanitized = LogSanitizer.Sanitize(value);
        var maxLength = options.MaxHeaderLength;

        return sanitized.Length > maxLength ? sanitized[..maxLength] : sanitized;
    }
}
