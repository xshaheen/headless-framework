// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Reflection;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Primitives;

namespace Headless.Api;

/// <summary>
/// Refuses an enum sent as a number in a route, query, header, or form value of a Minimal API endpoint, answering 400
/// <c>g:invalid_parameter_value</c> naming it, as the JSON body and an MVC action refuse it.
/// </summary>
/// <remarks>
/// <para>
/// ASP.NET Core parses an enum outside the body with <c>Enum.TryParse</c>, which accepts the member name as declared,
/// refuses anything else, and also accepts a number; it offers no way to change that. Every other rule is left to it:
/// the Headless web preset writes enums under their member names, so the text a client copies from a response is the
/// text <c>Enum.TryParse</c> reads. Only the number has to be refused here, before ASP.NET Core binds it.
/// </para>
/// <para>
/// The enum values to check are chosen once, when the endpoint is built, from the handler's parameters, so an endpoint
/// with none is left unwrapped. A request reads its values in place and allocates nothing.
/// </para>
/// </remarks>
internal sealed class EnumNumberGuard
{
    private readonly RequestEnumValue[] _route;
    private readonly RequestEnumValue[] _query;
    private readonly RequestEnumValue[] _headers;
    private readonly RequestEnumValue[] _form;
    private readonly RequestDelegate _next;

    private EnumNumberGuard(List<RequestEnumValue> values, RequestDelegate next)
    {
        _route = [.. values.Where(x => x.Source == RequestEnumSource.Route)];
        _query = [.. values.Where(x => x.Source == RequestEnumSource.Query)];
        _headers = [.. values.Where(x => x.Source == RequestEnumSource.Header)];
        _form = [.. values.Where(x => x.Source == RequestEnumSource.Form)];
        _next = next;
    }

    /// <summary>Wraps <paramref name="endpoint"/>'s request delegate when its handler binds an enum to check.</summary>
    public static void Apply(EndpointBuilder endpoint)
    {
        // A surface and an explicit call on the same endpoint must not wrap it twice.
        if (endpoint.Metadata.Contains(AppliedMarker.Instance))
        {
            return;
        }

        endpoint.Metadata.Add(AppliedMarker.Instance);

        if (
            endpoint.RequestDelegate is not { } next
            || endpoint.Metadata.OfType<MethodInfo>().FirstOrDefault() is not { } method
        )
        {
            return;
        }

        // A form member below the top level is left to ASP.NET Core.
        var values = RequestEnumValue
            .Collect(
                method,
                (endpoint as RouteEndpointBuilder)?.RoutePattern,
                endpoint.Metadata.OfType<IHttpMethodMetadata>().LastOrDefault()?.HttpMethods
            )
            .Where(x => !x.IsNested)
            .ToList();

        if (values.Count > 0)
        {
            endpoint.RequestDelegate = new EnumNumberGuard(values, next)._InvokeAsync;
        }
    }

    private Task _InvokeAsync(HttpContext context)
    {
        var request = context.Request;
        var failed = _CheckRoute(request) ?? _CheckQuery(request) ?? _CheckHeaders(request);

        if (failed is not null)
        {
            return RequestEnumText.RefuseAsync(context, failed);
        }

        if (_form.Length == 0 || !RequestEnumText.HasReadableForm(context))
        {
            return _next(context);
        }

        // ASP.NET Core reads the form before it binds, so reading it here costs nothing extra; awaiting it costs a state
        // machine only when the body has not arrived yet.
        var reading = request.ReadFormAsync(context.RequestAborted);

        if (!reading.IsCompletedSuccessfully)
        {
            return _InvokeAfterFormAsync(context, reading);
        }

#pragma warning disable CA1849 // False positive: the task completed successfully above, so Result returns without blocking.
        failed = _CheckForm(reading.Result);
#pragma warning restore CA1849

        return failed is null ? _next(context) : RequestEnumText.RefuseAsync(context, failed);
    }

    private async Task _InvokeAfterFormAsync(HttpContext context, Task<IFormCollection> reading)
    {
        IFormCollection form;

        try
        {
            form = await reading.ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is InvalidDataException or IOException)
        {
            // A malformed or oversized form is ASP.NET Core's to answer: it caches the failed read and turns it into its
            // own 400 when it binds, where escaping here would surface as a 500.
            await _next(context).ConfigureAwait(false);

            return;
        }

        var failed = _CheckForm(form);

        await (failed is null ? _next(context) : RequestEnumText.RefuseAsync(context, failed)).ConfigureAwait(false);
    }

    private string? _CheckRoute(HttpRequest request)
    {
        foreach (var value in _route)
        {
            if (
                request.RouteValues.TryGetValue(value.Name, out var raw)
                && raw is string text
                && RequestEnumText.IsNumeric(text)
            )
            {
                return value.Name;
            }
        }

        return null;
    }

    private string? _CheckQuery(HttpRequest request)
    {
        if (_query.Length == 0)
        {
            return null;
        }

        var query = request.Query;

        foreach (var value in _query)
        {
            if (query.TryGetValue(value.Name, out var raw) && _HasNumber(raw))
            {
                return value.Name;
            }
        }

        return null;
    }

    private string? _CheckHeaders(HttpRequest request)
    {
        foreach (var value in _headers)
        {
            if (request.Headers.TryGetValue(value.Name, out var raw) && _HasNumber(raw))
            {
                return value.Name;
            }
        }

        return null;
    }

    private string? _CheckForm(IFormCollection form)
    {
        foreach (var value in _form)
        {
            if (form.TryGetValue(value.Name, out var raw) && _HasNumber(raw))
            {
                return value.Name;
            }
        }

        return null;
    }

    private static bool _HasNumber(StringValues raw)
    {
        for (var i = 0; i < raw.Count; i++)
        {
            if (raw[i] is { } text && RequestEnumText.IsNumeric(text))
            {
                return true;
            }
        }

        return false;
    }

    private sealed class AppliedMarker
    {
        public static readonly AppliedMarker Instance = new();
    }
}
