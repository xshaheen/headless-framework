// Copyright (c) Mahmoud Shaheen. All rights reserved.

#pragma warning disable ASP0029 // Experimental, but resolvers are the only public way to tell ASP.NET Core that a parameter needs no validation filter.

using System.ComponentModel.DataAnnotations;
using System.Reflection;
using Microsoft.Extensions.Validation;

namespace Headless.Api.ServiceDefaults.Internal;

/// <summary>
/// Keeps ASP.NET Core from adding its validation filter to an endpoint where that filter can check nothing.
/// </summary>
/// <remarks>
/// <para>
/// <c>AddValidation()</c> reports every parameter of a class type as validatable, so each endpoint with one gets a filter
/// that allocates on every request. The filter checks the attributes on the parameter itself, and the members of its type
/// only through a resolver generated in the project that calls <c>AddValidation()</c>. An application that never calls it
/// has no such resolver: the ones generated for this assembly's own call know no application type.
/// </para>
/// <para>
/// The resolvers are read when an endpoint is built, not when the options are, so an application's own
/// <c>AddValidation()</c> or resolver counts whenever it registers it.
/// </para>
/// </remarks>
internal sealed class IdleValidationResolver(IValidatableInfoResolver inner, ValidationOptions options)
    : IValidatableInfoResolver
{
    private static readonly Assembly _Headless = typeof(IdleValidationResolver).Assembly;

    /// <summary>Wraps the resolvers generated for this assembly's <c>AddValidation()</c> call.</summary>
    public static void Wrap(ValidationOptions options)
    {
        for (var index = 0; index < options.Resolvers.Count; index++)
        {
            var resolver = options.Resolvers[index];

            if (resolver.GetType().Assembly == _Headless)
            {
                options.Resolvers[index] = new IdleValidationResolver(resolver, options);
            }
        }
    }

    public bool TryGetValidatableTypeInfo(Type type, [NotNullWhen(true)] out IValidatableTypeInfo? validatableInfo)
    {
        return inner.TryGetValidatableTypeInfo(type, out validatableInfo);
    }

    public bool TryGetValidatableParameterInfo(
        ParameterInfo parameterInfo,
        [NotNullWhen(true)] out IValidatableParameterInfo? validatableInfo
    )
    {
        if (_CanCheckMembers() || parameterInfo.IsDefined(typeof(ValidationAttribute), inherit: true))
        {
            return inner.TryGetValidatableParameterInfo(parameterInfo, out validatableInfo);
        }

        validatableInfo = null;

        return false;
    }

    private bool _CanCheckMembers()
    {
        foreach (var resolver in options.Resolvers)
        {
            if (resolver.GetType().Assembly != _Headless)
            {
                return true;
            }
        }

        return false;
    }
}
