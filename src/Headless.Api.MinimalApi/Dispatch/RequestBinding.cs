// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Reflection;
using Headless.Mediator;
using Headless.Primitives;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.Extensions.Primitives;

namespace Headless.Api;

/// <summary>Where the values of a mapped request come from: its JSON body, or the route, the query string, and headers.</summary>
internal sealed class RequestBinding
{
    private readonly string _method;
    private readonly string _pattern;

    private RequestBinding(string method, string pattern, bool readsBody)
    {
        _method = method;
        _pattern = pattern;
        ReadsBody = readsBody;
    }

    /// <summary>Whether the whole request is the JSON body.</summary>
    public bool ReadsBody { get; }

    public static RequestBinding Of<TRequest>(string method, string pattern)
    {
        if (HttpMethods.IsGet(method) || HttpMethods.IsDelete(method))
        {
            return new(method, pattern, readsBody: false);
        }

        var members = _MembersOf(typeof(TRequest));
        var route = _RouteNames(RoutePatternFactory.Parse(pattern));

        // A request with no members has nothing to read from a body, so its caller sends none.
        var fromParameters =
            members.Count == 0 || members.Exists(x => route.Contains(x.Name) || _HasBindingAttribute(x.Sources));

        return new(method, pattern, readsBody: !fromParameters);
    }

    public RouteHandlerBuilder Apply<TRequest>(RouteHandlerBuilder builder)
        where TRequest : IBaseRequest
    {
        // Every mapped request shares a few delegates, so without this the API document would name operations after them.
        builder.WithMetadata(new RequestNameMetadata(typeof(TRequest).Name));

        if (HttpMethods.IsGet(_method) || HttpMethods.IsDelete(_method))
        {
            return builder;
        }

        if (ReadsBody)
        {
            _RejectEmptyValueTypeBody<TRequest>(builder);
        }

        // The prefix of a route group is known only when the endpoint is built.
        builder.Finally(endpoint => _Verify(typeof(TRequest), (RouteEndpointBuilder)endpoint));

        return builder;
    }

    private void _Verify(Type request, RouteEndpointBuilder endpoint)
    {
        var route = _RouteNames(endpoint.RoutePattern);

        foreach (var member in _MembersOf(request))
        {
            if (ReadsBody)
            {
                if (route.Contains(member.Name))
                {
                    throw new InvalidOperationException(
                        $"{_method} '{endpoint.RoutePattern.RawText}' reads '{request}' from the JSON body, so "
                            + $"'{{{member.Name}}}' of the route group would never reach {member.Name}. Move the parameter "
                            + $"from the group into the pattern '{_pattern}', or remove the member."
                    );
                }
            }
            else if (!route.Contains(member.Name) && !_HasBindingAttribute(member.Sources) && _IsText(member, endpoint))
            {
                throw new InvalidOperationException(
                    $"{_method} '{endpoint.RoutePattern.RawText}' would read {member.Name} of '{request}' from the query "
                        + "string. Move it into the member that is the JSON body, or mark it with [FromQuery] to keep it "
                        + "there."
                );
            }
        }
    }

    // What ASP.NET Core decided about the member, instead of a second copy of its rules.
    private static bool _IsText(Member member, EndpointBuilder endpoint)
    {
        var type = Nullable.GetUnderlyingType(member.Type) ?? member.Type;

        return type == typeof(string)
            || type == typeof(string[])
            || type == typeof(StringValues)
            || endpoint
                .Metadata.OfType<IParameterBindingMetadata>()
                .Any(x => x.HasTryParse && string.Equals(x.Name, member.Name, StringComparison.OrdinalIgnoreCase));
    }

    private static HashSet<string> _RouteNames(RoutePattern pattern) =>
        pattern.Parameters.Select(static x => x.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);

    // A record puts the attributes of a positional member on the constructor parameter.
    private static List<Member> _MembersOf(Type request)
    {
        var parameters = request.GetConstructors().SelectMany(static x => x.GetParameters()).ToArray();

        return
        [
            .. request
                .GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .Where(x =>
                    x.SetMethod is { IsPublic: true }
                    || parameters.Any(p => string.Equals(p.Name, x.Name, StringComparison.OrdinalIgnoreCase))
                )
                .Select(x => new Member(
                    x.Name,
                    x.PropertyType,
                    [x, .. parameters.Where(p => string.Equals(p.Name, x.Name, StringComparison.OrdinalIgnoreCase))]
                )),
        ];
    }

    private static bool _HasBindingAttribute(IReadOnlyList<ICustomAttributeProvider> sources) =>
        sources
            .SelectMany(static x => x.GetCustomAttributes(inherit: true))
            .Any(static x =>
                x
                    is IFromRouteMetadata
                        or IFromQueryMetadata
                        or IFromHeaderMetadata
                        or IFromBodyMetadata
                        or IFromFormMetadata
                        or IFromServiceMetadata
            );

    // EmptyBodyBehavior.Allow binds an empty body on a value type as boxed default(TRequest) without failing
    // binding; inserting this filter at index 0 runs it ahead of group-level and endpoint-level validation filters
    // so an empty body answers 400 Bad Request rather than validating default(TRequest) as 422.
    private static void _RejectEmptyValueTypeBody<TRequest>(RouteHandlerBuilder builder)
    {
        if (!typeof(TRequest).IsValueType)
        {
            return;
        }

        builder.Add(static endpoint =>
            endpoint.FilterFactories.Insert(0, static (_, next) =>
                context =>
                    context.HttpContext.Features.Get<IHttpRequestBodyDetectionFeature>()?.CanHaveBody != true
                        ? ValueTask.FromResult<object?>(Error.InvalidRequest().ToHttpResult())
                        : next(context)
            )
        );
    }

    private sealed record Member(string Name, Type Type, IReadOnlyList<ICustomAttributeProvider> Sources);
}
