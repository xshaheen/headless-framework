// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Reflection;
using System.Text.Json.Serialization.Metadata;
using Headless.Mediator;
using Headless.Primitives;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;

namespace Headless.Api;

/// <summary>
/// Where the values of a mapped request come from: for a write, its JSON body with the members the route names taken
/// from the route; for any other request, each member's own source.
/// </summary>
internal sealed class RequestBinding
{
    private readonly string _method;

    private RequestBinding(string method, bool readsJson)
    {
        _method = method;
        ReadsJson = readsJson;
    }

    /// <summary>Whether the request is read as one JSON object, rather than member by member.</summary>
    public bool ReadsJson { get; }

    public static RequestBinding Of<TRequest>(string method)
    {
        if (HttpMethods.IsGet(method) || HttpMethods.IsDelete(method))
        {
            return new(method, readsJson: false);
        }

        var members = _MembersOf(typeof(TRequest));

        // A request with no members has nothing to read, and an attribute asks for a source of the member's own.
        return new(
            method,
            readsJson: members.Count > 0 && !members.Exists(static x => _HasBindingAttribute(x.Sources))
        );
    }

    public RouteHandlerBuilder Apply<TRequest>(RouteHandlerBuilder builder)
        where TRequest : IBaseRequest
    {
        // Every mapped request shares a few delegates, so without this the API document would name operations after them.
        builder.WithMetadata(new RequestNameMetadata(typeof(TRequest).Name));

        if (ReadsJson)
        {
            _RejectEmptyValueTypeBody<TRequest>(builder);
        }

        // The prefix of a route group is known only when the endpoint is built.
        builder.Finally(endpoint =>
        {
            var ifMatch = endpoint.Metadata.OfType<IfMatchMember>().LastOrDefault();
            var version = ifMatch?.Name;

            if (ReadsJson)
            {
                _TakeMembersFromRoute(typeof(TRequest), version, (RouteEndpointBuilder)endpoint);
            }
            else
            {
                if (!HttpMethods.IsGet(_method) && !HttpMethods.IsDelete(_method))
                {
                    _RefuseUnmarkedText(typeof(TRequest), version, (RouteEndpointBuilder)endpoint);
                }

                if (ifMatch is not null)
                {
                    IfMatchValue.FillQuery(endpoint, ifMatch);
                }
            }

            if (ifMatch is not null)
            {
                IfMatchValue.Require(endpoint, ifMatch);
            }
        });

        return builder;
    }

    private void _TakeMembersFromRoute(Type request, string? version, RouteEndpointBuilder endpoint)
    {
        var members = _MembersOf(request);
        var route = endpoint.RoutePattern.Parameters.Select(static x => x.Name).ToArray();
        var named = members
            .Select(x => (Member: x, RouteName: Array.Find(route, name => _IsSame(name, x.Name))))
            .Where(x => x.RouteName is not null && !string.Equals(x.Member.Name, version, StringComparison.Ordinal))
            .ToList();

        if (named.Count == 0 && version is null)
        {
            // Nothing to move, and the document still learns that the endpoint refuses a missing or null body.
            endpoint.Metadata.Add(new RouteBoundMembers(request, ReadsBody: true, []));

            return;
        }

        var options = endpoint.ApplicationServices.GetRequiredService<IOptions<JsonOptions>>().Value.SerializerOptions;
        var contract = options.GetTypeInfo(request);

        if (contract.Kind is not JsonTypeInfoKind.Object)
        {
            throw new InvalidOperationException(
                $"{_method} '{endpoint.RoutePattern.RawText}' takes {version ?? named[0].Member.Name} of '{request}' from "
                    + (version is null ? "the route, " : "If-Match, ")
                    + "but a custom JSON converter reads the request, so the value has no member to go to. Remove the "
                    + "converter, or mark each member with its source, such as [FromRoute] and [FromBody]."
            );
        }

        var bound = new RouteBoundMembers(
            request,
            ReadsBody: named.Count + (version is null ? 0 : 1) < members.Count,
            named.ConvertAll(x => new RouteBoundMember(
                x.RouteName!,
                x.Member.Name,
                _PropertyOf(contract, x.Member.Name)
                    ?? throw new InvalidOperationException(
                        $"{_method} '{endpoint.RoutePattern.RawText}' takes {x.Member.Name} of '{request}' from the route, "
                            + "but the JSON contract of the request leaves the member out, so the value would never reach "
                            + "it. Remove [JsonIgnore] from the member, or the parameter from the route."
                    )
            )),
            version is null
                ? null
                : _PropertyOf(contract, version)
                    ?? throw new InvalidOperationException(
                        $"{_method} '{endpoint.RoutePattern.RawText}' takes {version} of '{request}' from If-Match, but the "
                            + "JSON contract of the request leaves the member out, so the value would never reach it. "
                            + "Remove [JsonIgnore] from the member."
                    )
        );

        endpoint.Metadata.Add(bound);

        if (!bound.ReadsBody)
        {
            // Nothing is left for a body, so the endpoint accepts a request without one, and ignores one of any type.
            foreach (var accepts in endpoint.Metadata.OfType<IAcceptsMetadata>().ToArray())
            {
                endpoint.Metadata.Remove(accepts);
            }
        }

        endpoint.RequestDelegate = new RouteValueJson(bound, options, endpoint.RequestDelegate!).InvokeAsync;
    }

    // A source-generated contract keeps no member after trimming, so the JSON name stands in for it. An ignored member
    // stays in the contract with nothing that reads or writes it.
    private static JsonPropertyInfo? _PropertyOf(JsonTypeInfo contract, string member) =>
        contract.Properties.FirstOrDefault(x =>
            (x.Get is not null || x.Set is not null)
            && (
                x.AttributeProvider is MemberInfo declared
                    ? string.Equals(declared.Name, member, StringComparison.Ordinal)
                    : _IsSame(x.Name, member)
            )
        );

    private void _RefuseUnmarkedText(Type request, string? version, RouteEndpointBuilder endpoint)
    {
        foreach (var member in _MembersOf(request))
        {
            if (
                !string.Equals(member.Name, version, StringComparison.Ordinal)
                && !endpoint.RoutePattern.Parameters.Any(x => _IsSame(x.Name, member.Name))
                && !_HasBindingAttribute(member.Sources)
                && _IsText(member, endpoint)
            )
            {
                throw new InvalidOperationException(
                    $"{_method} '{endpoint.RoutePattern.RawText}' would read {member.Name} of '{request}' from the query "
                        + "string, because another member has a binding attribute. Mark it with [FromQuery] to keep it "
                        + "there, or move it into the member marked with [FromBody]."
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

    private static bool _IsSame(string routeName, string member) =>
        string.Equals(routeName, member, StringComparison.OrdinalIgnoreCase);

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
