// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using AwesomeAssertions;
using Headless.Checks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Headless.Permissions.Testing;

/// <summary>
/// Asserts that every endpoint a host maps makes an explicit authorization decision: it requires a permission or
/// another explicit policy, allows anonymous callers, or requires sign-in and carries
/// <see cref="ExemptFromPermissionsAttribute"/>.
/// </summary>
/// <remarks>
/// <para>By default, an endpoint passes when its metadata holds any of these:</para>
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
///   <item><description>
///     <see cref="ExemptFromPermissionsAttribute"/> beside authorization data such as <c>[Authorize]</c>; an exemption
///     alone fails, because it waives the permission and the endpoint would still admit anonymous callers.
///   </description></item>
/// </list>
/// <para>
/// An endpoint fails when it has no authorization metadata, when its only authorization data names no policy (a bare
/// <c>[Authorize]</c>, <c>RequireAuthorization()</c>, or <c>[Authorize(Roles = "...")]</c>, which leave the decision to
/// the default policy and any roles), or when a policy name it carries does not resolve, even beside
/// <c>[AllowAnonymous]</c>, because the authorization middleware resolves every named policy first. It also fails when
/// an <c>[AllowAnonymous]</c> from an outer scope (a route group, a controller, or <c>MapControllers()</c>) voids
/// authorization (a policy, permission, or <c>[Authorize]</c>) the endpoint declares nearer to itself, because the
/// middleware then skips it; an <c>[AllowAnonymous]</c> on the endpoint or action itself, inside an authorized group
/// or controller, passes. The fallback policy does not count, because
/// it is not declared on the endpoint. Only endpoint metadata is read: an MVC <c>AuthorizeFilter</c> added to
/// <c>MvcOptions.Filters</c> is not seen.
/// </para>
/// <para>
/// Enable <see cref="EndpointPermissionAssertionOptions.RequirePermissionName"/> to require a policy name that matches
/// a defined permission, while retaining anonymous endpoints and authorized exemptions.
/// </para>
/// </remarks>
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
    /// <exception cref="InvalidOperationException">
    /// An endpoint names a policy and the host registers no <see cref="IAuthorizationPolicyProvider"/>.
    /// </exception>
    public static Task ShouldDeclarePermissionOnEveryEndpointAsync(IServiceProvider services) =>
        _AssertAsync(services, new EndpointPermissionAssertionOptions());

    /// <summary>
    /// Checks the started host's endpoint inventory using the supplied options. A failure lists each failing
    /// endpoint's HTTP methods, route pattern, and reason.
    /// </summary>
    /// <param name="services">The services of a started host.</param>
    /// <param name="configure">Configures permission-name requirements and endpoint exclusions.</param>
    /// <returns>A task that faults with an assertion failure when an included endpoint fails the check.</returns>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="services"/> or <paramref name="configure"/> is <see langword="null"/>.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// An included endpoint names a policy and the host registers no <see cref="IAuthorizationPolicyProvider"/>,
    /// or strict mode needs to verify a permission definition and the host registers no
    /// <see cref="IPermissionDefinitionManager"/>.
    /// </exception>
    public static async Task ShouldDeclarePermissionOnEveryEndpointAsync(
        IServiceProvider services,
        Action<EndpointPermissionAssertionOptions> configure
    )
    {
        Argument.IsNotNull(services);
        Argument.IsNotNull(configure);
        var options = new EndpointPermissionAssertionOptions();
        configure(options);
        await _AssertAsync(services, options).ConfigureAwait(false);
    }

    private static async Task _AssertAsync(IServiceProvider services, EndpointPermissionAssertionOptions options)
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

        var undeclared = new List<string>();

        foreach (var endpoint in endpoints)
        {
            if (options.Exclude?.Invoke(endpoint) == true)
            {
                continue;
            }

            var gap = await _FindGapAsync(endpoint.Metadata, services, options.RequirePermissionName)
                .ConfigureAwait(false);

            if (gap is not null)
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
                + "Protect each one with a permission, such as RequirePermission(OrderPermissions.Edit) on a Minimal API "
                + "endpoint or [Authorize(\"Orders.Edit\")] on an MVC action, allow anonymous callers with [AllowAnonymous], or, for an "
                + "endpoint any signed-in user may call, add [ExemptFromPermissions(\"<reason>\")] beside [Authorize]."
        );
    }

    private static async Task<string?> _FindGapAsync(
        EndpointMetadataCollection metadata,
        IServiceProvider services,
        bool requirePermissionName
    )
    {
        var authorizeData = metadata.GetOrderedMetadata<IAuthorizeData>();
        var policyNames = authorizeData
            .Select(data => data.Policy)
            .OfType<string>()
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        // The authorization middleware combines every named policy before it honors AllowAnonymous, so a name that
        // resolves to nothing throws "policy not found" on the first request, even on an anonymous endpoint.
        if (policyNames.Count > 0)
        {
            var policyProvider = services.GetRequiredService<IAuthorizationPolicyProvider>();
            foreach (var policyName in policyNames)
            {
                if (await policyProvider.GetPolicyAsync(policyName).ConfigureAwait(false) is null)
                {
                    return $"policy '{policyName}' is neither a defined permission nor a registered policy";
                }
            }
        }

        var permissionNames = _GetRequiredPermissionNames(metadata);

        if (permissionNames.Count > 0)
        {
            var definitions = services.GetRequiredService<IPermissionDefinitionManager>();
            foreach (var permissionName in permissionNames)
            {
                if (await definitions.FindAsync(permissionName).ConfigureAwait(false) is null)
                {
                    return $"permission '{permissionName}' is not defined, so no caller is ever granted it";
                }
            }
        }

        if (_FindVoidedPolicy(metadata) is { } voided)
        {
            return $"[AllowAnonymous] applied before it, by an outer scope or earlier on this endpoint, voids {voided}; "
                + "anonymous callers reach it";
        }

        if (metadata.GetMetadata<IAllowAnonymous>() is not null || (!requirePermissionName && policyNames.Count > 0))
        {
            return null;
        }

        var hasAttachedAuthorization =
            metadata.GetMetadata<AuthorizationPolicy>() is not null
            || metadata.GetOrderedMetadata<IAuthorizationRequirementData>().Any(data => data.GetRequirements().Any());

        if (!requirePermissionName && hasAttachedAuthorization)
        {
            return null;
        }

        // RequirePermission attaches the permission itself, and the check above proved that each one is defined.
        if (permissionNames.Count > 0)
        {
            return null;
        }

        // An exemption waives the permission, not sign-in: without authorization data the endpoint is anonymous.
        if (metadata.GetMetadata<ExemptFromPermissionsAttribute>() is not null)
        {
            return authorizeData.Count > 0 || hasAttachedAuthorization
                ? null
                : "[ExemptFromPermissions] waives the permission, not sign-in; add [Authorize] beside it, or use "
                    + "[AllowAnonymous]";
        }

        if (requirePermissionName && policyNames.Count > 0)
        {
            var definitions = services.GetRequiredService<IPermissionDefinitionManager>();
            var prefix = services.GetService<IOptions<PermissionManagementOptions>>()?.Value.PolicyNamePrefix;

            foreach (var policyName in policyNames)
            {
                if (
                    prefix is not null
                    && (!policyName.StartsWith(prefix, StringComparison.Ordinal) || policyName.Length == prefix.Length)
                )
                {
                    continue;
                }

                var permissionName = prefix is null ? policyName : policyName[prefix.Length..];
                if (await definitions.FindAsync(permissionName).ConfigureAwait(false) is not null)
                {
                    return null;
                }
            }

            return policyNames.Count == 1
                ? $"policy '{policyNames[0]}' is not a permission name"
                : $"none of the policies '{string.Join("', '", policyNames)}' names a permission";
        }

        if (hasAttachedAuthorization)
        {
            return "attached authorization declares no permission name";
        }

        if (authorizeData.Count == 0)
        {
            return "no authorization metadata";
        }

        return authorizeData.Any(data => !string.IsNullOrWhiteSpace(data.Roles))
            ? "[Authorize] names roles but no policy"
            : "[Authorize] names no policy, so only the default policy applies";
    }

    private static List<string> _GetRequiredPermissionNames(EndpointMetadataCollection metadata)
    {
        var requirements = metadata
            .GetOrderedMetadata<AuthorizationPolicy>()
            .SelectMany(policy => policy.Requirements)
            .Concat(metadata.GetOrderedMetadata<IAuthorizationRequirementData>().SelectMany(x => x.GetRequirements()));

        return _GetPermissionNames(requirements);
    }

    private static List<string> _GetPermissionNames(IEnumerable<IAuthorizationRequirement> requirements)
    {
        return
        [
            .. requirements
                .SelectMany(requirement =>
                    requirement switch
                    {
                        PermissionRequirement single => [single.Permission],
                        PermissionsRequirement several => several.Permissions,
                        _ => (IReadOnlyList<Permission>)[],
                    }
                )
                .Select(permission => permission.Name)
                .Distinct(StringComparer.Ordinal),
        ];
    }

    // The authorization middleware skips every policy once any IAllowAnonymous is present, so a policy declared nearer
    // the endpoint than the last AllowAnonymous never runs. An AllowAnonymous nearer than every policy is the
    // endpoint's own deliberate opening and passes.
    private static string? _FindVoidedPolicy(EndpointMetadataCollection metadata)
    {
        if (metadata.GetMetadata<IAllowAnonymous>() is null)
        {
            return null;
        }

        var scoped = _InScopeOrder(metadata);
        var lastAnonymous = -1;

        for (var i = 0; i < scoped.Length; i++)
        {
            if (scoped[i] is IAllowAnonymous)
            {
                lastAnonymous = i;
            }
        }

        string? fallbackVoided = null;

        for (var i = lastAnonymous + 1; i < scoped.Length; i++)
        {
            switch (scoped[i])
            {
                case IAuthorizeData { Policy: { } policy } when !string.IsNullOrWhiteSpace(policy):
                    return $"policy '{policy}'";
                case AuthorizationPolicy attached:
                    return _DescribePermissions(attached.Requirements) ?? "its attached policy";
                case IAuthorizationRequirementData data
                    when data.GetRequirements().ToArray() is { Length: > 0 } requirements:
                    return _DescribePermissions(requirements) ?? _DescribeRequirements(data, requirements);
                case IAuthorizeData authorize:
                    // RequireAuthorization(policy => ...) adds a bare IAuthorizeData beside its AuthorizationPolicy,
                    // so prefer a named policy, permission, or requirement when one appears later in the same scope.
                    fallbackVoided ??= _DescribeAuthorizeData(authorize);
                    break;
            }
        }

        return fallbackVoided;
    }

    private static string _DescribeAuthorizeData(IAuthorizeData authorize)
    {
        if (!string.IsNullOrWhiteSpace(authorize.Roles))
        {
            return $"[Authorize(Roles = \"{authorize.Roles}\")]";
        }

        if (!string.IsNullOrWhiteSpace(authorize.AuthenticationSchemes))
        {
            return $"[Authorize(AuthenticationSchemes = \"{authorize.AuthenticationSchemes}\")]";
        }

        return "[Authorize]";
    }

    private static string? _DescribePermissions(IEnumerable<IAuthorizationRequirement> requirements)
    {
        return _GetPermissionNames(requirements) switch
        {
            [] => null,
            [var name] => $"permission '{name}'",
            var names => $"permissions '{string.Join("', '", names)}'",
        };
    }

    // An attribute's name is what the reader finds beside the endpoint. Anything else came from a convention method,
    // whose metadata type can be private, so its requirements say more than its own name.
    private static string _DescribeRequirements(
        IAuthorizationRequirementData data,
        IAuthorizationRequirement[] requirements
    )
    {
        return data is Attribute
            ? $"its {data.GetType().Name} requirement"
            : $"its {string.Join(", ", requirements.Select(requirement => requirement.GetType().Name))}";
    }

    // Minimal API metadata is already outer to inner: group conventions, handler attributes, endpoint conventions.
    // MVC adds the controller and action attributes just before the ActionDescriptor, after any route group
    // conventions, and appends the MapControllers() conventions after it, so those move ahead of the attributes.
    private static object[] _InScopeOrder(EndpointMetadataCollection metadata)
    {
        if (metadata.GetMetadata<ActionDescriptor>() is not { } action)
        {
            return [.. metadata];
        }

        var actionIndex = -1;

        for (var i = 0; i < metadata.Count; i++)
        {
            if (ReferenceEquals(metadata[i], action))
            {
                actionIndex = i;
                break;
            }
        }

        var attributesStart = actionIndex - action.EndpointMetadata.Count;

        if (actionIndex < 0 || attributesStart < 0)
        {
            return [.. metadata];
        }

        var attributes = metadata.Skip(attributesStart).Take(action.EndpointMetadata.Count).ToArray();

        return
        [
            .. metadata.Take(attributesStart),
            .. metadata.Skip(actionIndex + 1),
            .. action is ControllerActionDescriptor controllerAction
                ? _InDeclarationOrder(controllerAction, attributes)
                : attributes,
        ];
    }

    // Reflection lists an inherited attribute after the derived type's own, so an [AllowAnonymous] on a base controller
    // would read as nearer than the derived controller's [Authorize]. Each attribute takes the rank of the innermost
    // declaration level that declares an equal attribute, most-base controller type first and the action method last,
    // and a stable sort puts the farther levels first. An item no level declares, such as metadata an application-model
    // convention added, keeps the rank of the item before it.
    private static IEnumerable<object> _InDeclarationOrder(ControllerActionDescriptor action, object[] attributes)
    {
        var levels = new List<object[]>();

        for (var type = action.ControllerTypeInfo.AsType(); type is not null; type = type.BaseType)
        {
            levels.Insert(0, type.GetCustomAttributes(inherit: false));
        }

        var controllerLevel = levels.Count - 1;
        var baseMethod = action.MethodInfo.GetBaseDefinition();
        var methodLevels = new List<object[]>();

        if (baseMethod == action.MethodInfo)
        {
            methodLevels.Add(action.MethodInfo.GetCustomAttributes(inherit: false));
        }
        else
        {
            const BindingFlags flags =
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly;

            for (var type = action.MethodInfo.DeclaringType; type is not null; type = type.BaseType)
            {
                foreach (var candidate in type.GetMethods(flags))
                {
                    if (_HasSameBaseDefinition(candidate, baseMethod))
                    {
                        methodLevels.Insert(0, candidate.GetCustomAttributes(inherit: false));
                        break;
                    }
                }

                if (type == baseMethod.DeclaringType)
                {
                    break;
                }
            }
        }

        levels.AddRange(methodLevels);

        var ranks = new int[attributes.Length];
        var previous = controllerLevel;

        for (var i = 0; i < attributes.Length; i++)
        {
            var rank = previous;

            for (var level = levels.Count - 1; level >= 0; level--)
            {
                if (levels[level].Any(declared => declared.Equals(attributes[i])))
                {
                    rank = level;
                    break;
                }
            }

            ranks[i] = previous = rank;
        }

        return Enumerable.Range(0, attributes.Length).OrderBy(i => ranks[i]).Select(i => attributes[i]);
    }

    private static bool _HasSameBaseDefinition(MethodInfo candidate, MethodInfo baseMethod)
    {
        var candidateBase = candidate.GetBaseDefinition();

        return candidateBase == baseMethod
            || (
                candidateBase.MetadataToken == baseMethod.MetadataToken
                && candidateBase.Module == baseMethod.Module
                && candidateBase.DeclaringType == baseMethod.DeclaringType
            );
    }

    private static string _Describe(Endpoint endpoint)
    {
        if (endpoint is not RouteEndpoint route)
        {
            return endpoint.DisplayName ?? endpoint.GetType().Name;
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
