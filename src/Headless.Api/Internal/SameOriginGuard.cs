// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Reflection;
using System.Runtime.CompilerServices;
using Headless.Api.Resources;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.Extensions.DependencyInjection;

namespace Headless.Api;

/// <summary>
/// Applies an endpoint's same-origin requirement or exemption, shared by the <c>RequireSameOrigin()</c> convention and
/// the MVC <c>[RequireSameOrigin]</c> attribute so both answer one request the same way.
/// </summary>
internal static class SameOriginGuard
{
    // An endpoint's metadata is fixed once routing builds it, so the deciding entry, which costs a reflection walk on
    // an MVC action, is resolved once per endpoint.
    private static readonly ConditionalWeakTable<Endpoint, StrongBox<object?>> _Resolved = [];

    /// <summary>
    /// Returns whether the request may proceed: the deciding entry of the routed endpoint either exempts it or names
    /// the policy <see cref="SameOriginRequest.IsAllowed"/> applies. <paramref name="fallback"/> decides when the
    /// endpoint carries neither, as for a global MVC filter, or when the request has no routed endpoint.
    /// </summary>
    public static bool IsAllowed(HttpContext context, ISameOriginMetadata fallback)
    {
        var deciding = context.GetEndpoint() is { } endpoint
            ? _Resolved.GetValue(endpoint, static endpoint => new(Resolve(endpoint.Metadata))).Value ?? fallback
            : fallback;

        return deciding is not ISameOriginMetadata requirement
            || SameOriginRequest.IsAllowed(context.Request, requirement.MissingOriginPolicy);
    }

    /// <summary>
    /// The <see cref="ISameOriginMetadata"/> or <see cref="IAllowCrossOriginMetadata"/> entry that decides for an
    /// endpoint, or <see langword="null"/> when it has neither. A declared attribute wins over a convention. On an MVC
    /// action the nearest declaration wins: the action, then the methods it overrides, then the controller, then its
    /// base types. Among the conventions the last one wins, so an endpoint's follows its group's.
    /// </summary>
    /// <remarks>
    /// An MVC action's attributes are read from the member that declares them, not from their place in the metadata:
    /// MVC lists a derived controller's attributes before its base's, and appends a copy of each filter attribute after
    /// the action, so position would let a base controller's <c>[AllowCrossOrigin]</c> outrank the derived
    /// controller's <c>[RequireSameOrigin]</c>. When one MVC declaration carries both, the guard wins. On any other
    /// endpoint a guard attribute guards nothing, because only MVC runs it as a filter, so it does not count there; an
    /// exempting attribute needs no filter and counts wherever the metadata lists it, because a Minimal API handler
    /// bound as a <c>RequestDelegate</c> exposes its attributes but not its method.
    /// </remarks>
    public static object? Resolve(IReadOnlyList<object> metadata)
    {
        ControllerActionDescriptor? action = null;
        object? exemptingAttribute = null;
        object? convention = null;

        foreach (var item in metadata)
        {
            switch (item)
            {
                case ControllerActionDescriptor descriptor:
                    action ??= descriptor;
                    break;
                case Attribute when item is IAllowCrossOriginMetadata:
                    exemptingAttribute = item;
                    break;
                case Attribute:
                    break;
                case ISameOriginMetadata or IAllowCrossOriginMetadata:
                    convention = item;
                    break;
            }
        }

        var declared = action is not null ? _DeclaredOn(action) : exemptingAttribute;

        return declared ?? convention;
    }

    private static object? _DeclaredOn(ControllerActionDescriptor action)
    {
        for (MethodInfo? method = action.MethodInfo; method is not null; method = _OverriddenBy(method))
        {
            if (_Deciding(method.GetCustomAttributes(inherit: false)) is { } found)
            {
                return found;
            }
        }

        for (Type? controller = action.ControllerTypeInfo; controller is not null; controller = controller.BaseType)
        {
            if (_Deciding(controller.GetCustomAttributes(inherit: false)) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    // The base-class method that method overrides, or null when it declares a new slot. Each base type is searched
    // on its own declarations, where one name and parameter list match at most one method, so a hiding method further
    // down the hierarchy cannot make the lookup ambiguous.
    private static MethodInfo? _OverriddenBy(MethodInfo method)
    {
        if (method.GetBaseDefinition().DeclaringType == method.DeclaringType)
        {
            return null;
        }

        var parameters = Array.ConvertAll(method.GetParameters(), static parameter => parameter.ParameterType);

        for (var type = method.DeclaringType?.BaseType; type is not null; type = type.BaseType)
        {
            var overridden = type.GetMethod(
                method.Name,
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly,
                binder: null,
                parameters,
                modifiers: null
            );

            if (overridden is { IsVirtual: true })
            {
                return overridden;
            }
        }

        return null;
    }

    private static object? _Deciding(object[] attributes)
    {
        object? exempting = null;

        foreach (var attribute in attributes)
        {
            if (attribute is ISameOriginMetadata)
            {
                return attribute;
            }

            if (attribute is IAllowCrossOriginMetadata)
            {
                exempting ??= attribute;
            }
        }

        return exempting;
    }

    /// <summary>The 403 <c>g:cross_origin_request_refused</c> problem a refused request answers with.</summary>
    public static ProblemDetails CreateRefusal(HttpContext context)
    {
        var refused = GeneralMessageDescriber.CrossOriginRequestRefused();

        return context
            .RequestServices.GetRequiredService<IProblemDetailsCreator>()
            .Forbidden(refused.Description, refused);
    }

    /// <summary>Writes the refusal as the response.</summary>
    public static Task WriteRefusalAsync(HttpContext context)
    {
        return TenantCatalogRejectionWriter.WriteAsync(context, StatusCodes.Status403Forbidden, CreateRefusal(context));
    }
}
