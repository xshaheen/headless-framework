// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;
using Microsoft.AspNetCore.Http;

namespace Headless.Api;

/// <summary>
/// The authorization-denial instrument of the <see cref="ApiDiagnostics.MeterName"/> meter: one measurement for each
/// challenge or forbid the policy evaluator returns.
/// </summary>
/// <remarks>
/// The meter comes from the host's <see cref="IMeterFactory"/>, so each service provider has its own and two hosts in
/// one process never count into each other.
/// </remarks>
internal sealed class AuthorizationDenialMetrics
{
    internal const string RequestsDeniedName = "headless.api.requests.denied";

    /// <summary>Why the request was denied: <c>unauthenticated</c> (challenged) or <c>forbidden</c>.</summary>
    internal const string TagReason = "headless.api.authorization.reason";

    /// <summary>
    /// The kind of the first requirement a forbidden request failed: the requirement's type name without its
    /// <c>AuthorizationRequirement</c> or <c>Requirement</c> suffix, in snake case (<c>permission</c>, <c>roles</c>,
    /// <c>claims</c>, <c>tenant</c>). Absent on a challenge, which carries no failed requirement.
    /// </summary>
    internal const string TagRequirement = "headless.api.authorization.requirement";

    /// <summary>
    /// The endpoint's named policies, distinct, sorted ordinally, and joined with a comma. A permission endpoint's policy
    /// is the permission name. Absent when the endpoint names no policy.
    /// </summary>
    internal const string TagPolicy = "headless.api.authorization.policy";

    internal const string ReasonUnauthenticated = "unauthenticated";

    internal const string ReasonForbidden = "forbidden";

    // Requirement types are compiled code, so the cache and the tag values it yields stay bounded.
    private static readonly ConcurrentDictionary<Type, string> _RequirementKinds = new();

    private readonly Counter<long> _requestsDenied;

    public AuthorizationDenialMetrics(IMeterFactory meterFactory)
    {
#pragma warning disable CA2000 // The IMeterFactory owns and disposes the meters it creates.
        var meter = meterFactory.Create(ApiDiagnostics.MeterName);
#pragma warning restore CA2000

        _requestsDenied = meter.CreateCounter<long>(
            RequestsDeniedName,
            unit: "{request}",
            description: "Requests the authorization policy evaluator challenged or forbade, by reason, failed "
                + "requirement kind, and endpoint policy."
        );
    }

    /// <summary>Counts <paramref name="result"/> when it is a challenge or a forbid.</summary>
    public void Record(PolicyAuthorizationResult result, HttpContext context)
    {
        if (!_requestsDenied.Enabled || !(result.Challenged || result.Forbidden))
        {
            return;
        }

        var tags = new TagList { { TagReason, result.Forbidden ? ReasonForbidden : ReasonUnauthenticated } };

        if (result.Forbidden && result.AuthorizationFailure?.FailedRequirements.FirstOrDefault() is { } requirement)
        {
            tags.Add(TagRequirement, _GetRequirementKind(requirement.GetType()));
        }

        if (_GetPolicies(context.GetEndpoint()) is { } policies)
        {
            tags.Add(TagPolicy, policies);
        }

        _requestsDenied.Add(1, tags);
    }

    private static string? _GetPolicies(Endpoint? endpoint)
    {
        if (endpoint is null)
        {
            return null;
        }

        var names = endpoint
            .Metadata.GetOrderedMetadata<IAuthorizeData>()
            .Select(static authorizeData => authorizeData.Policy)
            .Where(static name => !string.IsNullOrEmpty(name))
            .Select(static name => name!)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToList();

        return names.Count == 0 ? null : string.Join(',', names);
    }

    private static string _GetRequirementKind(Type requirementType)
    {
        return _RequirementKinds.GetOrAdd(
            requirementType,
            static type =>
            {
                var name = type.Name;

                // A generic type's name ends with its arity (`1), which is not part of the kind.
                var arity = name.IndexOf('`', StringComparison.Ordinal);

                if (arity >= 0)
                {
                    name = name[..arity];
                }

                foreach (var suffix in (ReadOnlySpan<string>)["AuthorizationRequirement", "Requirement"])
                {
                    if (name.Length > suffix.Length && name.EndsWith(suffix, StringComparison.Ordinal))
                    {
                        name = name[..^suffix.Length];

                        break;
                    }
                }

                return JsonNamingPolicy.SnakeCaseLower.ConvertName(name);
            }
        );
    }
}
