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
        return RequestForm.IsReadable(context) ? _InvokeWithFormAsync(context) : _next(context);
    }

    private async Task _InvokeWithFormAsync(HttpContext context)
    {
        if (
            await RequestForm.TryReadAsync(context).ConfigureAwait(false) is not { } form
            || _WithoutBlanks(form) is not { } sent
        )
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
        if (!form.Any(static field => RequestForm.IsBlank(field.Value)))
        {
            return null;
        }

        // Sorted, so one search tells whether an item was sent. Listing every item of every key would let a small form
        // of deeply indexed keys fill the memory.
        string[] sentKeys =
        [
            .. form.Where(static field => !RequestForm.IsBlank(field.Value)).Select(static field => field.Key),
            .. form.Files.Select(static file => file.Name),
        ];
        Array.Sort(sentKeys, StringComparer.OrdinalIgnoreCase);

        var sent = new Dictionary<string, StringValues>(form.Count, StringComparer.OrdinalIgnoreCase);

        foreach (var (key, values) in form)
        {
            // ASP.NET Core reads a collection up to its first missing index, so dropping a blank item would lose every
            // item after it.
            if (!RequestForm.IsBlank(values) || (_ItemOf(key) is { } item && !_IsSent(sentKeys, item)))
            {
                sent.Add(key, values);
            }
        }

        if (sent.Count == form.Count)
        {
            return null;
        }

        // ASP.NET Core finds the entries of a dictionary by their fields, never by their files, so an entry left with only
        // a file would take the upload with it.
        foreach (var file in form.Files)
        {
            if (file.Name.Contains('[', StringComparison.Ordinal))
            {
                sent.TryAdd(file.Name, "");
            }
        }

        return new FormCollection(sent, form.Files);
    }

    // The innermost collection item a key belongs to: "Rows[0].Tags[1]" for "Rows[0].Tags[1].Name". A field sent for it
    // was sent for the items around it too.
    private static string? _ItemOf(string key)
    {
        for (var close = key.LastIndexOf(']', StringComparison.Ordinal); close > 0; )
        {
            var open = key.LastIndexOf('[', close, StringComparison.Ordinal);

            if (open < 0)
            {
                return null;
            }

            // A dictionary's key is not a position, so leaving one out hides nothing.
            if (close > open + 1 && key.AsSpan()[(open + 1)..close].IndexOfAnyExceptInRange('0', '9') < 0)
            {
                return key[..(close + 1)];
            }

            close = key.LastIndexOf(']', open, StringComparison.Ordinal);
        }

        return null;
    }

    // The keys that start with an item sort right after it, so only the first one at or after it can match.
    private static bool _IsSent(string[] sentKeys, string item)
    {
        var index = Array.BinarySearch(sentKeys, item, StringComparer.OrdinalIgnoreCase);
        index = index < 0 ? ~index : index;

        return index < sentKeys.Length && sentKeys[index].StartsWith(item, StringComparison.OrdinalIgnoreCase);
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
}
