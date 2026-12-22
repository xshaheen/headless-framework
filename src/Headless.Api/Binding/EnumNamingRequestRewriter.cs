// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Serializer;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Primitives;

namespace Headless.Api;

/// <summary>
/// Rewrites one endpoint's enum values from the host's spelling to the C# member names before ASP.NET Core binds them.
/// </summary>
/// <remarks>
/// The rewritten values replace the request's own, so a handler that also reads the query, header, route, or form
/// collection sees the member name. The raw query string keeps the client's text, because an application builds paging
/// and self links from it. An empty value is left alone: ASP.NET Core decides whether it means "absent".
/// </remarks>
internal sealed class EnumNamingRequestRewriter
{
    // ASP.NET Core's form mapper refuses a form nested deeper than this.
    private const int _MaxFormDepth = 64;

    private const int _MaxParsedPairs = 32;

    private readonly List<RequestEnumFormLoop> _formLoops;
    private readonly RequestDelegate _next;
    private readonly BoundEnum[] _route;
    private readonly BoundEnum[] _query;
    private readonly BoundEnum[] _headers;
    private readonly BoundEnum[] _form;

    // One name may bind to two different enums, which the single pass over the query string cannot serve.
    private readonly bool _hasDistinctQueryNames;

    // Without nested names each value is looked up directly instead of matching every key of the form.
    private readonly bool _hasPlainFormNames;

    public EnumNamingRequestRewriter(
        EnumNaming naming,
        List<RequestEnumValue> values,
        List<RequestEnumFormLoop> formLoops,
        RequestDelegate next
    )
    {
        _formLoops = formLoops;
        _next = next;
        _route = _From(RequestEnumSource.Route);
        _query = _From(RequestEnumSource.Query);
        _headers = _From(RequestEnumSource.Header);
        _form = _From(RequestEnumSource.Form);
        _hasDistinctQueryNames =
            _query.Select(x => x.Value.Name).ToHashSet(StringComparer.OrdinalIgnoreCase).Count == _query.Length;
        _hasPlainFormNames = formLoops.Count == 0 && !_form.Any(x => x.Value.IsNested);

        BoundEnum[] _From(RequestEnumSource source) =>
            [.. values.Where(x => x.Source == source).Select(x => new BoundEnum(x, naming))];
    }

    public Task InvokeAsync(HttpContext context)
    {
        var request = context.Request;
        var refused = _RewriteRoute(request) ?? _RewriteQuery(context) ?? _RewriteHeaders(request);

        if (refused is not null)
        {
            return RequestEnumText.RefuseAsync(context, refused);
        }

        return _form.Length == 0 || !RequestEnumText.HasReadableForm(context)
            ? _next(context)
            : _InvokeWithFormAsync(context);
    }

    private async Task _InvokeWithFormAsync(HttpContext context)
    {
        IFormCollection form;

        try
        {
            form = await context.Request.ReadFormAsync(context.RequestAborted).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is InvalidDataException or IOException)
        {
            // A malformed or oversized form is ASP.NET Core's to answer: it caches the failed read and turns it into its
            // own 400 when it binds, where escaping here would surface as a 500.
            await _next(context).ConfigureAwait(false);

            return;
        }

        if (_RewriteForm(context.Request, form) is { } refused)
        {
            await RequestEnumText.RefuseAsync(context, refused).ConfigureAwait(false);

            return;
        }

        await _next(context).ConfigureAwait(false);
    }

    private string? _RewriteRoute(HttpRequest request)
    {
        if (_route.Length == 0)
        {
            return null;
        }

        var values = request.RouteValues;

        foreach (var bound in _route)
        {
            if (values.TryGetValue(bound.Value.Name, out var raw) && raw is string text)
            {
                if (!_TryRewrite(bound, text, out var rewritten))
                {
                    return bound.Value.Name;
                }

                values[bound.Value.Name] = rewritten.ToString();
            }
        }

        return null;
    }

    private string? _RewriteQuery(HttpContext context)
    {
        // Read from the feature: HttpRequest would fetch it for its own cache, which binding then discards.
        if (
            _query.Length == 0
            || context.Features.Get<IHttpRequestFeature>()?.QueryString is not { Length: > 0 } queryString
        )
        {
            return null;
        }

        var pairs = queryString.AsSpan().Count('&') + 1;

        // Middleware that read the query left it parsed. Finding repeated names is quadratic here, so a long query is
        // left to ASP.NET Core's dictionary too.
        return pairs <= _MaxParsedPairs && _hasDistinctQueryNames && context.Features.Get<IQueryFeature>() is null
            ? _ParseQuery(context, queryString, pairs)
            : _RewriteParsedQuery(context);
    }

    private string? _ParseQuery(HttpContext context, string queryString, int pairs)
    {
        var rewritten = new RewrittenQueryFeature(context, queryString, pairs);

        foreach (var pair in new QueryStringEnumerable(queryString))
        {
            var name = pair.DecodeName().Span;
            var text = pair.DecodeValue().Span;
            var index = rewritten.IndexOf(name);
            var bound = _FindQuery(name);
            StringValues value;

            if (bound is null || text.IsWhiteSpace())
            {
                value = text.ToString();
            }
            else if (bound.Names.TryGetMemberNames(text, out var memberNames))
            {
                value = memberNames;
            }
            else
            {
                return bound.Value.Name;
            }

            // Reuses the declared name when the client wrote the same one.
            var key = bound is not null && name.SequenceEqual(bound.Value.Name) ? bound.Value.Name : name.ToString();

            if (index < 0)
            {
                rewritten.Add(key, value);
            }
            else if (bound is null || bound.CanRepeat)
            {
                rewritten.Append(index, key, value);
            }
            else
            {
                return bound.Value.Name;
            }
        }

        context.Features.Set<IQueryFeature>(rewritten);

        return null;
    }

    private string? _RewriteParsedQuery(HttpContext context)
    {
        var query = context.Request.Query;
        ReplacedQueryFeature? replaced = null;

        foreach (var bound in _query)
        {
            if (!query.TryGetValue(bound.Value.Name, out var raw))
            {
                continue;
            }

            if (!_TryRewrite(bound, raw, out var rewritten))
            {
                return bound.Value.Name;
            }

            replaced ??= new(context.Features.GetRequiredFeature<IQueryFeature>(), query);
            replaced.Replace(bound.Value.Name, rewritten);
        }

        if (replaced is not null)
        {
            context.Features.Set<IQueryFeature>(replaced);
        }

        return null;
    }

    private BoundEnum? _FindQuery(ReadOnlySpan<char> name)
    {
        foreach (var bound in _query)
        {
            if (name.Equals(bound.Value.Name, StringComparison.OrdinalIgnoreCase))
            {
                return bound;
            }
        }

        return null;
    }

    private string? _RewriteHeaders(HttpRequest request)
    {
        if (_headers.Length == 0)
        {
            return null;
        }

        var headers = request.Headers;

        foreach (var bound in _headers)
        {
            if (headers.TryGetValue(bound.Value.Name, out var raw))
            {
                // ASP.NET Core splits a header's list only for an array.
                if (bound.Value.IsCollection)
                {
                    raw = headers.GetCommaSeparatedValues(bound.Value.Name);
                }

                if (!_TryRewrite(bound, raw, out var rewritten))
                {
                    return bound.Value.Name;
                }

                if (bound.Value.IsCollection)
                {
                    // Quotes a [Flags] combination, so ASP.NET Core does not split it into two items.
                    headers.SetCommaSeparatedValues(bound.Value.Name, rewritten.ToArray()!);
                }
                else
                {
                    headers[bound.Value.Name] = rewritten;
                }
            }
        }

        return null;
    }

    private string? _RewriteForm(HttpRequest request, IFormCollection form)
    {
        RewrittenFormCollection? changed = null;

        if (_hasPlainFormNames)
        {
            foreach (var bound in _form)
            {
                if (form.TryGetValue(bound.Value.Name, out var raw))
                {
                    if (!_TryRewrite(bound, raw, out var rewritten))
                    {
                        return bound.Value.Name;
                    }

                    changed ??= new(form);
                    changed.Replace(bound.Value.Name, rewritten);
                }
            }
        }
        else
        {
            foreach (var (key, raw) in form)
            {
                if (_FindForm(_WithoutIndexes(key)) is not { } bound)
                {
                    continue;
                }

                if (!_TryRewrite(bound, raw, out var rewritten))
                {
                    return key;
                }

                changed ??= new(form);
                changed.Replace(key, rewritten);
            }
        }

        if (changed is not null)
        {
            request.Form = changed;
        }

        return null;
    }

    private BoundEnum? _FindForm(string name)
    {
        for (var depth = 0; depth <= _MaxFormDepth; depth++)
        {
            if (
                Array.Find(_form, x => string.Equals(x.Value.Name, name, StringComparison.OrdinalIgnoreCase)) is
                { } bound
            )
            {
                return bound;
            }

            if (_formLoops.Select(x => x.Unwind(name)).FirstOrDefault(x => x is not null) is not { } outer)
            {
                return null;
            }

            name = outer;
        }

        return null;
    }

    private static bool _TryRewrite(BoundEnum bound, StringValues raw, out StringValues rewritten)
    {
        if (raw.Count == 1)
        {
            var text = raw[0];
            if (string.IsNullOrWhiteSpace(text))
            {
                rewritten = raw;
                return true;
            }

            var valid = bound.Names.TryGetMemberNames(text, out var member);
            rewritten = member;
            return valid;
        }

        // ASP.NET Core joins the repeated values of a single parameter with commas, and Enum.TryParse would combine them
        // into a value the client never sent.
        if (raw.Count > 1 && !bound.CanRepeat)
        {
            rewritten = default;

            return false;
        }

        var texts = new string?[raw.Count];

        for (var i = 0; i < raw.Count; i++)
        {
            if (string.IsNullOrWhiteSpace(raw[i]))
            {
                texts[i] = raw[i];
            }
            else if (bound.Names.TryGetMemberNames(raw[i], out var memberNames))
            {
                texts[i] = memberNames;
            }
            else
            {
                rewritten = default;

                return false;
            }
        }

        rewritten = texts;

        return true;
    }

    // Items[3].Status arrives as declared by RequestEnumValue: Items[].Status.
    private static string _WithoutIndexes(string key)
    {
        if (!key.Contains('[', StringComparison.Ordinal))
        {
            return key;
        }

        var name = new StringBuilder(key.Length);
        var inIndex = false;

        foreach (var character in key)
        {
            inIndex = inIndex && character != ']';

            if (!inIndex)
            {
                name.Append(character);
            }

            inIndex = inIndex || character == '[';
        }

        return name.ToString();
    }

    private sealed class BoundEnum(RequestEnumValue value, EnumNaming naming)
    {
        public RequestEnumValue Value => value;

        /// <summary>Whether several values under the name are allowed: for a list, or flags to combine.</summary>
        public bool CanRepeat { get; } =
            value.IsCollection || value.EnumType.IsDefined(typeof(FlagsAttribute), inherit: false);

        // Built on the first request, so an enum whose names collide fails its own endpoint and not the routing graph.
        public EnumNames Names => field ??= naming.For(value.EnumType);
    }
}
