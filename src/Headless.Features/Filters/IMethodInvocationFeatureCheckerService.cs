// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Reflection;
using Headless.Checks;

namespace Headless.Features;

/// <summary>Checks feature requirements declared on a method being invoked, throwing when a required feature is disabled.</summary>
public interface IMethodInvocationFeatureCheckerService
{
    /// <summary>
    /// Evaluates all <see cref="RequiresFeatureAttribute"/> instances on the method described by
    /// <paramref name="context"/> and throws if any required feature is not enabled.
    /// </summary>
    /// <param name="context">The context describing the method being checked.</param>
    /// <param name="cancellationToken">The abort token.</param>
    /// <exception cref="ArgumentNullException"><paramref name="context"/> or <see cref="MethodInvocationFeatureCheckerContext.Method"/> is <see langword="null"/>.</exception>
    /// <exception cref="Headless.Primitives.ConflictException">A required feature is not enabled.</exception>
    Task CheckAsync(MethodInvocationFeatureCheckerContext context, CancellationToken cancellationToken = default);
}

/// <summary>Carries the reflection metadata needed to check feature requirements for a single method invocation.</summary>
/// <param name="Method">The method being invoked.</param>
public sealed record MethodInvocationFeatureCheckerContext(MethodInfo Method);

/// <summary>Default <see cref="IMethodInvocationFeatureCheckerService"/> implementation.</summary>
internal sealed class MethodInvocationFeatureCheckerService(IFeatureManager featureManager)
    : IMethodInvocationFeatureCheckerService
{
    /// <summary>
    /// A method's attributes never change, so the reflection result is memoized for the process rather than
    /// re-materialized on every intercepted invocation (the previous shape walked the method's attributes
    /// twice and the declaring type's once, per call). Keyed by <see cref="MethodInfo"/>, whose equality is
    /// handle-based, and bounded by the set of intercepted methods in the loaded assemblies.
    /// </summary>
    private static readonly ConcurrentDictionary<MethodInfo, FeatureRequirements> _RequirementsCache = new();

    /// <inheritdoc/>
    public async Task CheckAsync(
        MethodInvocationFeatureCheckerContext context,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(context);
        Argument.IsNotNull(context.Method);

        var requirements = _RequirementsCache.GetOrAdd(context.Method, static method => _ResolveRequirements(method));

        if (requirements.IsCheckDisabled)
        {
            return;
        }

        foreach (var (requiresAll, features) in requirements.Required)
        {
            await featureManager.EnsureEnabledAsync(requiresAll, features, cancellationToken).ConfigureAwait(false);
        }
    }

    private static FeatureRequirements _ResolveRequirements(MethodInfo methodInfo)
    {
        List<RequiresFeatureAttribute> methodRequirements = [];

        foreach (var level in _EnumerateMethodOverrideChain(methodInfo))
        {
            var declared = level.GetCustomAttributes(inherit: false);
            var hasDisable = false;

            foreach (var attribute in declared)
            {
                if (attribute is DisableFeatureCheckAttribute)
                {
                    hasDisable = true;
                    break;
                }
            }

            if (hasDisable)
            {
                if (methodRequirements.Count == 0)
                {
                    return new FeatureRequirements(IsCheckDisabled: true, Required: []);
                }

                // A more-derived override declared [RequiresFeature], which wins over an inherited
                // [DisableFeatureCheck]; stop walking so requirements below the base opt-out do not leak past it.
                break;
            }

            foreach (var attribute in declared)
            {
                if (attribute is RequiresFeatureAttribute requiresFeature)
                {
                    methodRequirements.Add(requiresFeature);
                }
            }
        }

        IEnumerable<RequiresFeatureAttribute> attributes = methodRequirements;

        if (methodInfo.IsPublic && methodInfo.DeclaringType is { } declaringType)
        {
            var requiresFeatureAttributes = declaringType
                .GetCustomAttributes(inherit: true)
                .OfType<RequiresFeatureAttribute>();

            // Union, not Concat: Attribute equality is value-based, so a requirement declared identically on
            // both the method and its declaring type is applied once.
            attributes = attributes.Union(requiresFeatureAttributes);
        }

        return new FeatureRequirements(
            IsCheckDisabled: false,
            Required:
            [
                .. attributes.Select(attribute =>
                    (attribute.IsAnd, attribute.Features.Select(Feature.FromRuntimeName<bool>).ToArray())
                ),
            ]
        );
    }

    private static IEnumerable<MethodInfo> _EnumerateMethodOverrideChain(MethodInfo methodInfo)
    {
        yield return methodInfo;

        if (!methodInfo.IsVirtual || methodInfo.DeclaringType is not { } declaringType)
        {
            yield break;
        }

        var target = methodInfo.IsGenericMethod ? methodInfo.GetGenericMethodDefinition() : methodInfo;
        var root = target.GetBaseDefinition();

        if (root == target || root.DeclaringType is not { } rootDeclaringType)
        {
            yield break;
        }

        const BindingFlags flags =
            BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

        for (
            var type = declaringType.BaseType;
            type is not null && rootDeclaringType.IsAssignableFrom(type);
            type = type.BaseType
        )
        {
            foreach (var candidate in type.GetMethods(flags))
            {
                if (
                    candidate.IsVirtual
                    && string.Equals(candidate.Name, methodInfo.Name, StringComparison.Ordinal)
                    && candidate.GetBaseDefinition() == root
                )
                {
                    yield return candidate;
                    break;
                }
            }
        }
    }

    private readonly record struct FeatureRequirements(
        bool IsCheckDisabled,
        (bool RequiresAll, Feature<bool>[] Features)[] Required
    );
}
