// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Reflection;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.Extensions.Primitives;

namespace Headless.Api;

/// <summary>
/// Removes the blank fields of a form before ASP.NET Core binds it, so an optional member binds <see langword="null"/>
/// and a required one answers 400, as when the field is not sent.
/// </summary>
internal sealed class BlankFormValues
{
    private readonly RequestDelegate _next;

    private BlankFormValues(RequestDelegate next)
    {
        _next = next;
    }

    /// <summary>Wraps <paramref name="endpoint"/>'s request delegate when its handler binds a form.</summary>
    public static void Apply(EndpointBuilder endpoint)
    {
        // A group and an explicit call on the same endpoint must not wrap it twice.
        if (endpoint.Metadata.Contains(AppliedMarker.Instance))
        {
            return;
        }

        endpoint.Metadata.Add(AppliedMarker.Instance);

        // An endpoint that binds no form may read the body itself, so reading it here would take it away.
        if (
            endpoint.RequestDelegate is { } next
            && endpoint.Metadata.OfType<MethodInfo>().FirstOrDefault() is { } method
            && _BindsForm(method)
        )
        {
            endpoint.RequestDelegate = new BlankFormValues(next)._InvokeAsync;
        }
    }

    /// <summary>
    /// Adds a filter that answers 400 when no field of the form matched a form type the handler declares non-nullable.
    /// ASP.NET Core passes <see langword="null"/> then, without checking the type's required members.
    /// </summary>
    public static void RefuseMissingForm(EndpointBuilder endpoint)
    {
        if (endpoint.Metadata.OfType<MethodInfo>().FirstOrDefault() is not { } method)
        {
            return;
        }

        var nullability = new NullabilityInfoContext();

        // Only the handler's own parameters: ASP.NET Core builds no endpoint whose [AsParameters] type holds a form type.
        var required = method
            .GetParameters()
            .Where(parameter =>
                !parameter.ParameterType.IsValueType
                && _IsForm(parameter, parameter.ParameterType)
                && nullability.Create(parameter).ReadState is NullabilityState.NotNull
            )
            .Select(static parameter => parameter.Position)
            .ToArray();

        if (required.Length == 0)
        {
            return;
        }

        // First, so no other filter sees the missing value.
        endpoint.FilterFactories.Insert(0, (_, next) =>
            context =>
                Array.Exists(required, position => context.Arguments[position] is null)
                    ? ValueTask.FromResult<object?>(TypedResults.StatusCode(StatusCodes.Status400BadRequest))
                    : next(context)
        );
    }

    private Task _InvokeAsync(HttpContext context)
    {
        return RequestEnumText.HasReadableForm(context) ? _InvokeWithFormAsync(context) : _next(context);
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

        if (_WithoutBlanks(form) is not { } sent)
        {
            await _next(context).ConfigureAwait(false);

            return;
        }

        context.Request.Form = sent;

        try
        {
            await _next(context).ConfigureAwait(false);
        }
        finally
        {
            // An endpoint that runs next for the same request, such as an error page, reads what the client sent.
            context.Request.Form = form;
        }
    }

    private static FormCollection? _WithoutBlanks(IFormCollection form)
    {
        if (!form.Any(static field => _IsBlank(field.Value)))
        {
            return null;
        }

        var sentItems = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (key, values) in form)
        {
            if (!_IsBlank(values))
            {
                sentItems.UnionWith(_ItemsOf(key));
            }
        }

        var sent = new Dictionary<string, StringValues>(form.Count, StringComparer.OrdinalIgnoreCase);

        foreach (var (key, values) in form)
        {
            // ASP.NET Core reads a collection up to its first missing index, so dropping a blank item would lose every
            // item after it.
            if (!_IsBlank(values) || !_ItemsOf(key).All(sentItems.Contains))
            {
                sent.Add(key, values);
            }
        }

        return sent.Count == form.Count ? null : new FormCollection(sent, form.Files);
    }

    private static bool _IsBlank(StringValues values)
    {
        for (var index = 0; index < values.Count; index++)
        {
            if (!string.IsNullOrWhiteSpace(values[index]))
            {
                return false;
            }
        }

        return true;
    }

    // The collection items a key belongs to: "Rows[0]" and "Rows[0].Tags[1]" for "Rows[0].Tags[1].Name".
    private static IEnumerable<string> _ItemsOf(string key)
    {
        for (var open = key.IndexOf('[', StringComparison.Ordinal); open >= 0; open = key.IndexOf('[', open + 1))
        {
            var close = key.IndexOf(']', open);

            if (close < 0)
            {
                yield break;
            }

            // A dictionary's key is not a position, so leaving one out hides nothing.
            if (close > open + 1 && key.AsSpan()[(open + 1)..close].IndexOfAnyExceptInRange('0', '9') < 0)
            {
                yield return key[..(close + 1)];
            }
        }
    }

    private static bool _BindsForm(MethodInfo method)
    {
        return method
            .GetParameters()
            .Any(static parameter =>
                parameter.IsDefined(typeof(AsParametersAttribute), inherit: true)
                    ? AsParametersMembers
                        .Of(parameter.ParameterType)
                        .Any(static member => _IsForm(member.Attributes, member.Type))
                    : _IsForm(parameter, parameter.ParameterType)
            );
    }

    private static bool _IsForm(ICustomAttributeProvider attributes, Type type) =>
        attributes.GetCustomAttributes(inherit: true).Any(static x => x is IFromFormMetadata)
        || type == typeof(IFormFile)
        || type == typeof(IFormFileCollection)
        || type == typeof(IFormCollection)
        || type == typeof(IReadOnlyList<IFormFile>);

    private sealed class AppliedMarker
    {
        public static readonly AppliedMarker Instance = new();
    }
}
