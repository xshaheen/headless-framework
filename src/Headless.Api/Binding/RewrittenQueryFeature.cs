// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;

namespace Headless.Api;

/// <summary>
/// Serves a rewritten query collection beside the client's raw query string. Assigning <see cref="HttpRequest.Query"/>
/// would regenerate the query string from the collection.
/// </summary>
/// <remarks>
/// A changed query string, such as the one a status-code page re-executes with, or an assigned collection ends the
/// rewrite.
/// </remarks>
internal sealed class RewrittenQueryFeature : IQueryFeature
{
    private readonly HttpRequest _request;
    private readonly IQueryFeature _inner;
    private readonly QueryString _original;
    private IQueryCollection? _rewritten;

    private RewrittenQueryFeature(HttpRequest request, IQueryFeature inner, IQueryCollection rewritten)
    {
        _request = request;
        _inner = inner;
        _original = request.QueryString;
        _rewritten = rewritten;
    }

    public IQueryCollection Query
    {
        get => _rewritten is not null && _request.QueryString == _original ? _rewritten : _inner.Query;
        set
        {
            _rewritten = null;
            _inner.Query = value;
        }
    }

    public static void Install(HttpContext context, IQueryCollection rewritten)
    {
        // Reading the query, which the caller has done, creates the feature.
        var inner = context.Features.GetRequiredFeature<IQueryFeature>();
        context.Features.Set<IQueryFeature>(new RewrittenQueryFeature(context.Request, inner, rewritten));
    }
}
