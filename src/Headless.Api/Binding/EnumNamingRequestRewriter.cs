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

        // The enums that read one name are neighbors, so each reads what the client sent and not what the one before it
        // wrote. A list comes first, because it splits the header.
        BoundEnum[] _From(RequestEnumSource source) =>
            [
                .. values
                    .Where(x => x.Source == source)
                    .GroupBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
                    .SelectMany(x => x.OrderByDescending(value => value.IsCollection))
                    .Select(x => new BoundEnum(x, naming)),
            ];
    }

    public Task InvokeAsync(HttpContext context)
    {
        var request = context.Request;
        var refused = _RewriteRoute(request) ?? _RewriteQuery(context) ?? _RewriteHeaders(context);

        if (refused is not null)
        {
            return RequestEnumText.RefuseAsync(context, refused);
        }

        return _form.Length == 0 || !RequestForm.IsReadable(context) ? _next(context) : _InvokeWithFormAsync(context);
    }

    private async Task _InvokeWithFormAsync(HttpContext context)
    {
        // A re-executed request, such as an error page's, still carries the form the first endpoint rewrote.
        if (
            await RequestForm.TryReadAsync(context).ConfigureAwait(false) is { } form
            && _RewriteForm(context.Request, (form as RewrittenFormCollection)?.Source ?? form) is { } refused
        )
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
        string? name = null;
        string? text = null;
        string? written = null;
        Type? writtenEnumType = null;

        foreach (var bound in _route)
        {
            if (!string.Equals(bound.Value.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                name = bound.Value.Name;
                text = values.TryGetValue(name, out var raw) ? raw as string : null;
                written = null;
                writtenEnumType = null;
            }

            if (text is not null)
            {
                if (!_TryRewrite(bound, text, out var rewritten))
                {
                    return bound.Value.Name;
                }

                var rewrittenText = rewritten.ToString();

                if (written is null)
                {
                    values[bound.Value.Name] = rewrittenText;
                    written = rewrittenText;
                    writtenEnumType = bound.Value.EnumType;
                }
                else if (!string.Equals(written, rewrittenText, StringComparison.Ordinal))
                {
                    throw _ConflictingRewrite("route", bound.Value.Name, writtenEnumType!, bound.Value.EnumType);
                }
            }
        }

        return null;
    }

    private string? _RewriteQuery(HttpContext context)
    {
        if (_query.Length == 0)
        {
            return null;
        }

        var parsed = context.Features.Get<IQueryFeature>();

        // A re-executed request, such as an error page's, still carries the query the first endpoint rewrote.
        if (parsed is IRewrittenQueryFeature rewritten)
        {
            parsed = rewritten.Original;
            context.Features.Set(parsed);
        }

        // Middleware that read the query left it parsed, and one that replaced it may have left the query string empty.
        if (parsed is not null)
        {
            return _RewriteParsedQuery(context);
        }

        // Read from the feature: HttpRequest would fetch it for its own cache, which binding then discards.
        if (context.Features.Get<IHttpRequestFeature>()?.QueryString is not { Length: > 0 } queryString)
        {
            return null;
        }

        var pairs = queryString.AsSpan().Count('&') + 1;

        // Finding repeated names is quadratic here, so a long query is left to ASP.NET Core's dictionary.
        return pairs <= _MaxParsedPairs && _hasDistinctQueryNames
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
            else if (bound is null || bound.CanRepeatWith(text.IsWhiteSpace() || rewritten.EndsBlank(index)))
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
        string? name = null;
        var hasWritten = false;
        StringValues written = default;
        Type? writtenEnumType = null;

        foreach (var bound in _query)
        {
            if (!string.Equals(bound.Value.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                name = bound.Value.Name;
                hasWritten = false;
                written = default;
                writtenEnumType = null;
            }

            if (!query.TryGetValue(bound.Value.Name, out var raw))
            {
                continue;
            }

            if (!_TryRewrite(bound, raw, out var rewritten))
            {
                return bound.Value.Name;
            }

            if (!hasWritten)
            {
                replaced ??= new(context.Features.GetRequiredFeature<IQueryFeature>(), query);
                replaced.Replace(bound.Value.Name, rewritten);
                hasWritten = true;
                written = rewritten;
                writtenEnumType = bound.Value.EnumType;
            }
            else if (!_ValuesMatch(written, rewritten))
            {
                throw _ConflictingRewrite("query", bound.Value.Name, writtenEnumType!, bound.Value.EnumType);
            }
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

    private string? _RewriteHeaders(HttpContext context)
    {
        if (_headers.Length == 0)
        {
            return null;
        }

        var headers = context.Request.Headers;
        var sentHeaders = context.Features.Get<SentHeaders>();
        var name = "";
        StringValues sent = default;
        StringValues items = default;
        var hasWritten = false;
        var writtenIsCollection = false;
        StringValues written = default;
        Type? writtenEnumType = null;

        foreach (var bound in _headers)
        {
            if (!string.Equals(bound.Value.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                name = bound.Value.Name;
                sent = headers[name];
                hasWritten = false;
                writtenIsCollection = false;
                written = default;
                writtenEnumType = null;

                if (sentHeaders is not null && sentHeaders.TryGet(name, sent, out var original))
                {
                    headers[name] = sent = original;
                }

                // ASP.NET Core splits a header's list only for an array.
                items = bound.Value.IsCollection ? headers.GetCommaSeparatedValues(name) : default;
            }

            if (sent.Count == 0)
            {
                continue;
            }

            if (!_TryRewrite(bound, bound.Value.IsCollection ? items : sent, out var rewritten))
            {
                return name;
            }

            if (!hasWritten)
            {
                if (bound.Value.IsCollection)
                {
                    // Quotes a [Flags] combination, so ASP.NET Core does not split it into two items.
                    headers.SetCommaSeparatedValues(name, rewritten.ToArray()!);
                }
                else
                {
                    headers[name] = rewritten;
                }

                hasWritten = true;
                writtenIsCollection = bound.Value.IsCollection;
                written = rewritten;
                writtenEnumType = bound.Value.EnumType;
            }
            else if (
                !_ValuesMatch(written, rewritten)
                && !(
                    writtenIsCollection
                    && !bound.Value.IsCollection
                    && (
                        string.Equals(headers[name].ToString(), rewritten.ToString(), StringComparison.Ordinal)
                        || (headers[name].Count == 0 && rewritten.Count == 1 && string.IsNullOrWhiteSpace(rewritten[0]))
                    )
                )
            )
            {
                throw _ConflictingRewrite("header", name, writtenEnumType!, bound.Value.EnumType);
            }

            if (sentHeaders is not null || !bound.Names.ReadsEveryMemberName)
            {
                if (sentHeaders is null)
                {
                    sentHeaders = new();
                    context.Features.Set(sentHeaders);
                }

                sentHeaders.Set(name, sent, headers[name]);
            }
        }

        return null;
    }

    private string? _RewriteForm(HttpRequest request, IFormCollection form)
    {
        RewrittenFormCollection? changed = null;

        if (_hasPlainFormNames)
        {
            string? name = null;
            var hasWritten = false;
            StringValues written = default;
            Type? writtenEnumType = null;

            foreach (var bound in _form)
            {
                if (!string.Equals(bound.Value.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    name = bound.Value.Name;
                    hasWritten = false;
                    written = default;
                    writtenEnumType = null;
                }

                // A field sent blank, once or repeated, may be dropped before it binds: TreatBlankFormValuesAsMissing().
                if (form.TryGetValue(bound.Value.Name, out var raw) && !RequestForm.IsBlank(raw))
                {
                    if (!_TryRewrite(bound, raw, out var rewritten))
                    {
                        return bound.Value.Name;
                    }

                    if (!hasWritten)
                    {
                        changed ??= new(form);
                        changed.Replace(bound.Value.Name, rewritten);
                        hasWritten = true;
                        written = rewritten;
                        writtenEnumType = bound.Value.EnumType;
                    }
                    else if (!_ValuesMatch(written, rewritten))
                    {
                        throw _ConflictingRewrite("form", bound.Value.Name, writtenEnumType!, bound.Value.EnumType);
                    }
                }
            }
        }
        else
        {
            foreach (var (key, raw) in form)
            {
                if (RequestForm.IsBlank(raw))
                {
                    continue;
                }

                var startIndex = _FindFormIndex(_WithoutIndexes(key));

                if (startIndex < 0)
                {
                    continue;
                }

                var matchName = _form[startIndex].Value.Name;
                var hasWritten = false;
                StringValues written = default;
                Type? writtenEnumType = null;

                for (var i = startIndex; i < _form.Length; i++)
                {
                    var bound = _form[i];

                    if (!string.Equals(bound.Value.Name, matchName, StringComparison.OrdinalIgnoreCase))
                    {
                        break;
                    }

                    if (!_TryRewrite(bound, raw, out var rewritten))
                    {
                        return key;
                    }

                    if (!hasWritten)
                    {
                        changed ??= new(form);
                        changed.Replace(key, rewritten);
                        hasWritten = true;
                        written = rewritten;
                        writtenEnumType = bound.Value.EnumType;
                    }
                    else if (!_ValuesMatch(written, rewritten))
                    {
                        throw _ConflictingRewrite("form", key, writtenEnumType!, bound.Value.EnumType);
                    }
                }
            }
        }

        if (changed is not null)
        {
            request.Form = changed;
        }

        return null;
    }

    private int _FindFormIndex(string name)
    {
        for (var depth = 0; depth <= _MaxFormDepth; depth++)
        {
            var index = Array.FindIndex(_form, x =>
                string.Equals(x.Value.Name, name, StringComparison.OrdinalIgnoreCase)
            );

            if (index >= 0)
            {
                return index;
            }

            if (_formLoops.Select(x => x.Unwind(name)).FirstOrDefault(x => x is not null) is not { } outer)
            {
                return -1;
            }

            name = outer;
        }

        return -1;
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
            if (bound.Value.IsCollection && string.IsNullOrWhiteSpace(raw[i]))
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

    private static bool _ValuesMatch(StringValues left, StringValues right)
    {
        if (left.Count != right.Count)
        {
            return false;
        }

        for (var i = 0; i < left.Count; i++)
        {
            if (!string.Equals(left[i], right[i], StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    private static InvalidOperationException _ConflictingRewrite(
        string source,
        string name,
        Type firstEnum,
        Type secondEnum
    ) =>
        new(
            $"The {source} parameter '{name}' binds both {firstEnum.Name} and {secondEnum.Name}, which rewrite the "
                + "same wire value to different C# member names."
        );

    private sealed class BoundEnum(RequestEnumValue value, EnumNaming naming)
    {
        public RequestEnumValue Value => value;

        /// <summary>Whether several values under the name are allowed: for a list, or flags to combine.</summary>
        public bool CanRepeat { get; } =
            value.IsCollection || value.EnumType.IsDefined(typeof(FlagsAttribute), inherit: false);

        /// <summary>
        /// Whether a value may join the ones before it. A blank one means "absent" only alone or as an item of a list; one
        /// among flags would make ASP.NET Core refuse the whole combination without naming the parameter.
        /// </summary>
        public bool CanRepeatWith(bool blank) => CanRepeat && (value.IsCollection || !blank);

        // Built on the first request, so an enum whose names collide fails its own endpoint and not the routing graph.
        public EnumNames Names => field ??= naming.For(value.EnumType);
    }
}
