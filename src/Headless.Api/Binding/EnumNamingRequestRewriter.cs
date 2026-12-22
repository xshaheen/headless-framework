// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Serializer;
using Microsoft.AspNetCore.Http;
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
internal sealed class EnumNamingRequestRewriter(
    EnumNaming naming,
    List<RequestEnumValue> values,
    List<RequestEnumFormLoop> formLoops,
    RequestDelegate next
)
{
    // ASP.NET Core's form mapper refuses a form nested deeper than this.
    private const int _MaxFormDepth = 64;

    private readonly RequestEnumValue[] _route = [.. values.Where(x => x.Source == RequestEnumSource.Route)];
    private readonly RequestEnumValue[] _query = [.. values.Where(x => x.Source == RequestEnumSource.Query)];
    private readonly RequestEnumValue[] _headers = [.. values.Where(x => x.Source == RequestEnumSource.Header)];
    private readonly RequestEnumValue[] _form = [.. values.Where(x => x.Source == RequestEnumSource.Form)];

    public Task InvokeAsync(HttpContext context)
    {
        var request = context.Request;
        var refused = _RewriteRoute(request) ?? _RewriteQuery(request) ?? _RewriteHeaders(request);

        if (refused is not null)
        {
            return RequestEnumText.RefuseAsync(context, refused);
        }

        return _form.Length == 0 || !RequestEnumText.HasReadableForm(context)
            ? next(context)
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
            await next(context).ConfigureAwait(false);

            return;
        }

        if (_RewriteForm(context.Request, form) is { } refused)
        {
            await RequestEnumText.RefuseAsync(context, refused).ConfigureAwait(false);

            return;
        }

        await next(context).ConfigureAwait(false);
    }

    private string? _RewriteRoute(HttpRequest request)
    {
        foreach (var value in _route)
        {
            if (request.RouteValues.TryGetValue(value.Name, out var raw) && raw is string text)
            {
                if (!_TryRewrite(value, text, out var rewritten))
                {
                    return value.Name;
                }

                request.RouteValues[value.Name] = rewritten.ToString();
            }
        }

        return null;
    }

    private string? _RewriteQuery(HttpRequest request)
    {
        RewrittenQueryFeature? changed = null;

        foreach (var value in _query)
        {
            if (request.Query.TryGetValue(value.Name, out var raw))
            {
                if (!_TryRewrite(value, raw, out var rewritten))
                {
                    return value.Name;
                }

                if (raw != rewritten)
                {
                    changed ??= new(request);
                    changed.Replace(value.Name, rewritten);
                }
            }
        }

        changed?.Install();

        return null;
    }

    private string? _RewriteHeaders(HttpRequest request)
    {
        foreach (var value in _headers)
        {
            if (request.Headers.TryGetValue(value.Name, out var raw))
            {
                // ASP.NET Core splits a header's list only for an array.
                if (value.IsCollection)
                {
                    raw = request.Headers.GetCommaSeparatedValues(value.Name);
                }

                if (!_TryRewrite(value, raw, out var rewritten))
                {
                    return value.Name;
                }

                if (value.IsCollection)
                {
                    // Quotes a [Flags] combination, so ASP.NET Core does not split it into two items.
                    request.Headers.SetCommaSeparatedValues(value.Name, rewritten.ToArray()!);
                }
                else
                {
                    request.Headers[value.Name] = rewritten;
                }
            }
        }

        return null;
    }

    private string? _RewriteForm(HttpRequest request, IFormCollection form)
    {
        Dictionary<string, StringValues>? changed = null;

        foreach (var (key, raw) in form)
        {
            if (_FindForm(_WithoutIndexes(key)) is not { } value)
            {
                continue;
            }

            if (!_TryRewrite(value, raw, out var rewritten))
            {
                return key;
            }

            changed ??= new(form, StringComparer.OrdinalIgnoreCase);
            changed[key] = rewritten;
        }

        if (changed is not null)
        {
            request.Form = new FormCollection(changed, form.Files);
        }

        return null;
    }

    private RequestEnumValue? _FindForm(string name)
    {
        for (var depth = 0; depth <= _MaxFormDepth; depth++)
        {
            if (Array.Find(_form, x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase)) is { } value)
            {
                return value;
            }

            if (formLoops.Select(x => x.Unwind(name)).FirstOrDefault(x => x is not null) is not { } outer)
            {
                return null;
            }

            name = outer;
        }

        return null;
    }

    private bool _TryRewrite(RequestEnumValue value, StringValues raw, out StringValues rewritten)
    {
        if (raw.Count == 1)
        {
            var text = raw[0];
            if (string.IsNullOrWhiteSpace(text))
            {
                rewritten = raw;
                return true;
            }

            var valid = naming.TryGetMemberNames(value.EnumType, text, out var member);
            rewritten = member;
            return valid;
        }

        // ASP.NET Core joins the repeated values of a single parameter with commas, and Enum.TryParse would combine them
        // into a value the client never sent.
        if (raw.Count > 1 && !value.IsCollection && !value.EnumType.IsDefined(typeof(FlagsAttribute), inherit: false))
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
            else if (naming.TryGetMemberNames(value.EnumType, raw[i], out var memberNames))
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
}
