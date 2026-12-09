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
    /// endpoint, or <see langword="null"/> when it has neither. A declared attribute wins over a convention. Among the
    /// declared attributes the nearest declaration wins: the action, then the methods it overrides, then the
    /// controller, then its base types. Among the conventions the last one wins, so an endpoint's follows its
    /// group's.
    /// </summary>
    /// <remarks>
    /// Declared attributes are read from the member that declares them, not from their place in the metadata: MVC
    /// lists a derived controller's attributes before its base's, and appends a copy of each filter attribute after
    /// the action, so position would let a base controller's <c>[AllowCrossOrigin]</c> outrank the derived
    /// controller's <c>[RequireSameOrigin]</c>. An attribute instance anywhere else in the metadata, such as one added
    /// through <c>WithMetadata</c>, does not count. A guard attribute counts only on an MVC action, the one place it
    /// runs as a filter; an exempting attribute needs no filter and counts on a Minimal API handler too. When one
    /// declaration carries both, the guard wins.
    /// </remarks>
    public static object? Resolve(IReadOnlyList<object> metadata)
    {
        ControllerActionDescriptor? action = null;
        MethodInfo? handler = null;
        object? convention = null;

        foreach (var item in metadata)
        {
            switch (item)
            {
                case ControllerActionDescriptor descriptor:
                    action ??= descriptor;
                    break;
                // Minimal API lists the handler's method first, before any convention.
                case MethodInfo method:
                    handler ??= method;
                    break;
                case Attribute:
                    break;
                case ISameOriginMetadata or IAllowCrossOriginMetadata:
                    convention = item;
                    break;
            }
        }

        var declared =
            action is not null ? _DeclaredOn(action)
            : handler is not null ? _DeclaredOn(handler, countGuards: false)
            : null;

        return declared ?? convention;
    }

    private static object? _DeclaredOn(ControllerActionDescriptor action)
    {
        return _DeclaredOn(action.MethodInfo, countGuards: true) ?? _DeclaredOn(action.ControllerTypeInfo);
    }

    private static object? _DeclaredOn(MethodInfo method, bool countGuards)
    {
        for (MethodInfo? current = method; current is not null; current = _OverriddenBy(current))
        {
            if (_Deciding(current.GetCustomAttributes(inherit: false), countGuards) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    private static object? _DeclaredOn(Type controller)
    {
        for (var current = controller; current is not null; current = current.BaseType)
        {
            if (_Deciding(current.GetCustomAttributes(inherit: false), countGuards: true) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    // The base-class method that method overrides, or null when it declares a new slot.
    private static MethodInfo? _OverriddenBy(MethodInfo method)
    {
        if (
            method.GetBaseDefinition().DeclaringType == method.DeclaringType
            || method.DeclaringType?.BaseType is not { } baseType
        )
        {
            return null;
        }

        var parameters = Array.ConvertAll(method.GetParameters(), static parameter => parameter.ParameterType);

        return baseType.GetMethod(
            method.Name,
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            binder: null,
            parameters,
            modifiers: null
        );
    }

    private static object? _Deciding(object[] attributes, bool countGuards)
    {
        object? exempting = null;

        foreach (var attribute in attributes)
        {
            if (countGuards && attribute is ISameOriginMetadata)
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
