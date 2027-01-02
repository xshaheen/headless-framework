// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Primitives;

namespace Headless.Api;

/// <summary>Fills the member of a mapped request that takes its value from the <c>If-Match</c> header.</summary>
internal static class IfMatchValue
{
    /// <summary>Checks the header before the request binds, so the member always has a version to take.</summary>
    public static void Require(EndpointBuilder endpoint, IfMatchMember member)
    {
        var next = endpoint.RequestDelegate!;
        var requirement = endpoint.Metadata.OfType<RequireIfMatchAttribute>().Last();
        var isNumber = member.Type != typeof(string);

        endpoint.RequestDelegate = context =>
        {
            var problem = IfMatchRequestValidator.Validate(context, requirement);

            if (problem is null && isNumber && _TagOf(context)?.TryGetUInt32(out _) is false)
            {
                problem = PreconditionProblems.Unsupported(
                    context.RequestServices.GetRequiredService<IProblemDetailsCreator>()
                );
            }

            return problem is null ? next(context) : TypedResults.Problem(problem).ExecuteAsync(context);
        };
    }

    /// <summary>
    /// Puts the version where ASP.NET Core reads the member of a request without a JSON body, in place of any value the
    /// client sent there.
    /// </summary>
    public static void FillQuery(EndpointBuilder endpoint, IfMatchMember member)
    {
        var next = endpoint.RequestDelegate!;
        var read = Of(member.Type);

        endpoint.RequestDelegate = async context =>
        {
            var request = context.Request;
            var (query, queryString) = (request.Query, request.QueryString);
            var filled = new Dictionary<string, StringValues>(StringComparer.OrdinalIgnoreCase);

            foreach (var (name, values) in query)
            {
                filled[name] = values;
            }

            filled[member.Name] = Convert.ToString(read(context), CultureInfo.InvariantCulture);
            request.Query = new QueryCollection(filled);

            try
            {
                await next(context).ConfigureAwait(false);
            }
            finally
            {
                // The setter of Query rewrites QueryString too, and request logs read it after the endpoint.
                request.Query = query;
                request.QueryString = queryString;
            }
        };
    }

    /// <summary>Reads the accepted tag as the type of the member, or <see langword="null"/> when there is none.</summary>
    /// <exception cref="ArgumentException">A tag cannot be read as <paramref name="type"/>.</exception>
    public static Func<HttpContext, object?> Of(Type type)
    {
        if (type == typeof(string))
        {
            return static context => _TagOf(context)?.OpaqueValue;
        }

        if ((Nullable.GetUnderlyingType(type) ?? type) == typeof(uint))
        {
            // Require has already refused a tag that does not decode.
            return static context => _TagOf(context)?.TryGetUInt32(out var version) is true ? version : null;
        }

        throw new ArgumentException(
            $"A member of type '{type}' cannot take its value from If-Match. Declare it as uint or string, or write a "
                + "handler that reads IIfMatchContext.",
            nameof(type)
        );
    }

    private static EntityTag? _TagOf(HttpContext context) =>
        context.RequestServices.GetRequiredService<IIfMatchContext>().EntityTag;
}
