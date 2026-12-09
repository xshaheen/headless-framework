// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics.CodeAnalysis;
using AwesomeAssertions;
using Headless.Checks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Headless.Permissions.Testing;

/// <summary>
/// Asserts that every endpoint a host maps makes an explicit authorization decision: it requires a permission or
/// another explicit policy, allows anonymous callers, or carries <see cref="ExemptFromPermissionsAttribute"/>.
/// </summary>
/// <remarks>
/// <para>An endpoint passes when its metadata holds any of these:</para>
/// <list type="bullet">
///   <item><description>
///     a policy name, from <c>[Authorize("Orders.Edit")]</c> or <c>RequireAuthorization("Orders.Edit")</c>, that the
///     registered <see cref="IAuthorizationPolicyProvider"/> resolves: a defined permission name through
///     <see cref="PermissionPolicyProvider"/>, or a policy registered with <c>AddPolicy</c>;
///   </description></item>
///   <item><description>
///     an <see cref="AuthorizationPolicy"/> or <see cref="IAuthorizationRequirementData"/> attached to the endpoint,
///     as <c>RequireAuthorization(policy =&gt; ...)</c> and framework-mapped routes such as the Headless dashboards
///     attach them;
///   </description></item>
///   <item><description><see cref="IAllowAnonymous"/>, from <c>[AllowAnonymous]</c> or <c>AllowAnonymous()</c>;</description></item>
///   <item><description><see cref="ExemptFromPermissionsAttribute"/>.</description></item>
/// </list>
/// <para>
/// An endpoint fails when it has no authorization metadata, when its only authorization data names no policy (a bare
/// <c>[Authorize]</c>, <c>RequireAuthorization()</c>, or <c>[Authorize(Roles = "...")]</c>, which leave the decision to
/// the default policy), or when a policy name it carries does not resolve. The fallback policy does not count, because
/// it is not declared on the endpoint. Only endpoint metadata is read: an MVC <c>AuthorizeFilter</c> added to
/// <c>MvcOptions.Filters</c> is not seen.
/// </para>
/// </remarks>
[PublicAPI]
public static class EndpointPermissionAssertions
{
    /// <summary>
    /// Reads every endpoint from the host's <see cref="EndpointDataSource"/> and fails, listing each undeclared
    /// endpoint's HTTP methods, route pattern, and reason, when any endpoint makes no explicit authorization decision.
    /// </summary>
    /// <param name="services">
    /// The services of a started host, such as <c>WebApplicationFactory.Services</c> or <c>WebApplication.Services</c>.
    /// A host maps its Minimal API endpoints and controllers when it starts, so an unstarted host lists none.
    /// </param>
    /// <returns>A task that faults with an assertion failure when an endpoint declares no authorization decision.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="services"/> is <see langword="null"/>.</exception>
    public static async Task ShouldDeclarePermissionOnEveryEndpointAsync(IServiceProvider services)
    {
        Argument.IsNotNull(services);

        var endpoints = services.GetService<EndpointDataSource>()?.Endpoints ?? [];

        // An empty inventory would pass for the wrong reason, typically because the host has not started yet.
        if (endpoints.Count == 0)
        {
            _Fail(
                "Expected the host to map endpoints, but its EndpointDataSource lists none. Start the host before "
                    + "the assertion, for example by creating a client from the WebApplicationFactory, so its "
                    + "Minimal API endpoints and controllers are mapped."
            );
        }

        var policyProvider = services.GetService<IAuthorizationPolicyProvider>();
        var undeclared = new List<string>();

        foreach (var endpoint in endpoints)
        {
            if (await _FindGapAsync(endpoint.Metadata, policyProvider).ConfigureAwait(false) is { } gap)
            {
                undeclared.Add($"  {_Describe(endpoint)}: {gap}");
            }
        }

        if (undeclared.Count == 0)
        {
            return;
        }

        undeclared.Sort(StringComparer.Ordinal);

        _Fail(
            "Expected every endpoint to declare a permission, [AllowAnonymous], or [ExemptFromPermissions], but "
                + $"{undeclared.Count} endpoint(s) declare none:{Environment.NewLine}"
                + string.Join(Environment.NewLine, undeclared)
                + Environment.NewLine
                + "Protect each one with a permission name as its policy, such as [Authorize(\"Orders.Edit\")] or "
                + "RequireAuthorization(\"Orders.Edit\"), allow anonymous callers with [AllowAnonymous], or record why "
                + "it needs no permission with [ExemptFromPermissions(\"<reason>\")]."
        );
    }

    private static async Task<string?> _FindGapAsync(
        EndpointMetadataCollection metadata,
        IAuthorizationPolicyProvider? policyProvider
    )
    {
        // The authorization middleware skips every policy of an endpoint that allows anonymous callers.
        if (metadata.GetMetadata<IAllowAnonymous>() is not null)
        {
            return null;
        }

        if (metadata.GetMetadata<ExemptFromPermissionsAttribute>() is not null)
        {
            return null;
        }

        if (
            metadata.GetMetadata<AuthorizationPolicy>() is not null
            || metadata.GetOrderedMetadata<IAuthorizationRequirementData>().Any(data => data.GetRequirements().Any())
        )
        {
            return null;
        }

        var authorizeData = metadata.GetOrderedMetadata<IAuthorizeData>();

        if (authorizeData.Count == 0)
        {
            return "no authorization metadata";
        }

        var policyNames = authorizeData
            .Select(data => data.Policy)
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        if (policyNames.Count == 0)
        {
            return "[Authorize] names no policy, so only the default policy applies";
        }

        if (policyProvider is null)
        {
            return $"policy '{policyNames[0]}' cannot resolve, because no IAuthorizationPolicyProvider is registered";
        }

        foreach (var policyName in policyNames)
        {
            // A name that resolves to nothing throws "policy not found" on the first request.
            if (await policyProvider.GetPolicyAsync(policyName!).ConfigureAwait(false) is null)
            {
                return $"policy '{policyName}' is neither a defined permission nor a registered policy";
            }
        }

        return null;
    }

    private static string _Describe(Endpoint endpoint)
    {
        if (endpoint is not RouteEndpoint route)
        {
            return endpoint.DisplayName ?? endpoint.ToString() ?? endpoint.GetType().Name;
        }

        var methods = endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods;
        var verb = methods is null || methods.Count == 0 ? "ANY" : string.Join(',', methods);
        var pattern = "/" + (route.RoutePattern.RawText ?? string.Empty).TrimStart('/');

        return
            string.IsNullOrEmpty(endpoint.DisplayName)
            || endpoint.DisplayName.Contains(pattern, StringComparison.Ordinal)
            ? $"{verb} {pattern}"
            : $"{verb} {pattern} ({endpoint.DisplayName})";
    }

    [DoesNotReturn]
    private static void _Fail(string message)
    {
        AssertionEngine.TestFramework.Throw(message);
        throw new InvalidOperationException(message);
    }
}
