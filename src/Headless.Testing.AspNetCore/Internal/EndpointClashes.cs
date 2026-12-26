// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections;
using System.Globalization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Matching;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.Extensions.DependencyInjection;

namespace Headless.Testing.AspNetCore.Internal;

/// <summary>
/// Finds endpoints that routing cannot tell apart. ASP.NET Core maps them without an error and throws
/// <c>AmbiguousMatchException</c> for each request that reaches them.
/// </summary>
/// <remarks>
/// The host's own <see cref="MatcherPolicy"/> services answer whether a verb, a host, a content type, or an encoding
/// separates two endpoints, so a policy the application adds counts without a rule here.
/// </remarks>
internal sealed class EndpointClashes(IServiceProvider services)
{
    private readonly MatcherPolicy[] _policies = [.. services.GetServices<MatcherPolicy>()];

    /// <summary>Lists each set of endpoints in which every endpoint clashes with every other.</summary>
    public IEnumerable<IReadOnlyList<RouteEndpoint>> Find(IEnumerable<Endpoint> endpoints)
    {
        var sameRoute = endpoints
            .OfType<RouteEndpoint>()
            .Where(_IsMatched)
            .GroupBy(static x => (x.Order, Shape: _ShapeOf(x.RoutePattern)), RouteComparer.Instance);

        foreach (var route in sameRoute)
        {
            RouteEndpoint[] candidates = [.. route];
            var found = new List<List<RouteEndpoint>>();

            for (var first = 0; first < candidates.Length; first++)
            {
                for (var second = first + 1; second < candidates.Length; second++)
                {
                    var left = candidates[first];
                    var right = candidates[second];

                    if (found.Exists(x => x.Contains(left) && x.Contains(right)) || !_Clash(left, right))
                    {
                        continue;
                    }

                    List<RouteEndpoint> clash = [left, right];
                    clash.AddRange(candidates.Skip(second + 1).Where(x => clash.TrueForAll(y => _Clash(y, x))));
                    found.Add(clash);
                }
            }

            foreach (var clash in found)
            {
                yield return clash;
            }
        }
    }

    // A dynamic endpoint stands for others that a policy picks for each request, so it has no answer of its own.
    private static bool _IsMatched(RouteEndpoint endpoint)
    {
        return endpoint.Metadata.GetMetadata<ISuppressMatchingMetadata>() is not { SuppressMatching: true }
            && endpoint.Metadata.GetMetadata<IDynamicEndpointMetadata>() is not { IsDynamic: true };
    }

    private bool _Clash(RouteEndpoint left, RouteEndpoint right)
    {
        Endpoint[] pair = [left, right];

        foreach (var policy in _policies)
        {
            if (policy is IEndpointComparerPolicy comparer && comparer.Comparer.Compare(left, right) != 0)
            {
                return false;
            }

            if (
                policy is INodeBuilderPolicy node
                && node.AppliesToEndpoints(pair)
                && !node.GetEdges(pair).Any(x => _HoldsBoth(policy, x))
            )
            {
                return false;
            }

            // Routing asks a policy that implements both interfaces in both phases, so the first answer is not enough.
            if (policy is IEndpointSelectorPolicy selector && !_IsHeadless(policy) && selector.AppliesToEndpoints(pair))
            {
                // It chooses by the request, as MVC action constraints do, so the pair may be told apart.
                return false;
            }
        }

        return true;
    }

    // Counts instead of looking for the pair, because a policy may put a replacement on the edge. ASP.NET Core's
    // content-type policy uses the empty state for a request without a content type and puts every endpoint there, so that
    // edge is no clash between a JSON and a form variant of one route. In an application's policy it is a state like any
    // other.
    private static bool _HoldsBoth(MatcherPolicy policy, PolicyNodeEdge edge)
    {
        return (edge.State is not "" || policy.GetType().Assembly != typeof(MatcherPolicy).Assembly)
            && edge.Endpoints.Distinct().Skip(1).Any();
    }

    // A Headless policy that only selects wraps or replaces the endpoint that is left and never chooses between two.
    private static bool _IsHeadless(MatcherPolicy policy)
    {
        var assembly = policy.GetType().Assembly.GetName().Name;

        return assembly is "Headless.Dashboard"
            || assembly?.StartsWith("Headless.Api", StringComparison.Ordinal) is true;
    }

    // What matching reads from a pattern. A parameter's name, its default, and whether it is optional are left out:
    // /a/{id} and /a/{key?} both match /a/5 with the same precedence.
    private static object[] _ShapeOf(RoutePattern pattern)
    {
        return
        [
            .. pattern.PathSegments.Select(segment => segment.Parts.SelectMany(x => _ShapeOf(pattern, x)).ToArray()),
        ];
    }

    private static object[] _ShapeOf(RoutePattern pattern, RoutePatternPart part)
    {
        return part switch
        {
            RoutePatternLiteralPart literal => ["literal", literal.Content.ToUpperInvariant()],
            RoutePatternSeparatorPart separator => ["literal", separator.Content.ToUpperInvariant()],
            RoutePatternParameterPart parameter when _RequiredValueOf(pattern, parameter) is { } value =>
            [
                "literal",
                value.ToUpperInvariant(),
            ],
            RoutePatternParameterPart parameter =>
            [
                parameter.IsCatchAll ? "catch-all" : "parameter",
                .. parameter
                    .ParameterPolicies.Select(static x => x.Content)
                    .OfType<string>()
                    .Select(_NormalizeConstraint)
                    .Distinct(StringComparer.Ordinal)
                    .Order(StringComparer.Ordinal),
                .. parameter.ParameterPolicies.Select(static x => x.ParameterPolicy).OfType<object>(),
            ],
            _ => [part],
        };
    }

    // Routing looks a constraint up without regard to case. Its arguments keep theirs: \d and \D are different patterns.
    private static string _NormalizeConstraint(string constraint)
    {
        var arguments = constraint.IndexOf('(', StringComparison.Ordinal);

        return arguments < 0
            ? constraint.ToUpperInvariant()
            : constraint[..arguments].ToUpperInvariant() + constraint[arguments..];
    }

    // Routing matches a parameter with a required value, such as a conventional route's {controller}, as that literal. It
    // ignores the required value of a catch-all.
    private static string? _RequiredValueOf(RoutePattern pattern, RoutePatternParameterPart parameter)
    {
        return
            !parameter.IsCatchAll
            && pattern.RequiredValues.TryGetValue(parameter.Name, out var value)
            && !ReferenceEquals(value, RoutePattern.RequiredValueAny)
            && Convert.ToString(value, CultureInfo.InvariantCulture) is { Length: > 0 } text
            ? text
            : null;
    }

    private sealed class RouteComparer : IEqualityComparer<(int Order, object[] Shape)>
    {
        public static RouteComparer Instance { get; } = new();

        public bool Equals((int Order, object[] Shape) x, (int Order, object[] Shape) y)
        {
            return x.Order == y.Order && StructuralComparisons.StructuralEqualityComparer.Equals(x.Shape, y.Shape);
        }

        public int GetHashCode((int Order, object[] Shape) obj)
        {
            return HashCode.Combine(obj.Order, StructuralComparisons.StructuralEqualityComparer.GetHashCode(obj.Shape));
        }
    }
}
