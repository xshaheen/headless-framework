// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Reflection;
using FluentValidation;
using Headless.Mediator;
using Headless.Testing.AspNetCore.Internal.ErrorCodes;
using Microsoft.Extensions.DependencyInjection;

namespace Headless.Testing.AspNetCore.Internal;

/// <summary>Compares the mediator requests of the named assemblies with the validators a host registers.</summary>
internal static class MissingValidators
{
    /// <summary>Lists the messages without a validator, and the allowed types that need no entry.</summary>
    public static (IReadOnlyList<Type> Missing, IReadOnlyList<Type> Stale) Find(
        IServiceProvider services,
        EndpointAssertionOptions options
    )
    {
        if (options.ValidatedAssemblies.Count == 0 && options.AllowedTypes.Count == 0)
        {
            return ([], []);
        }

        var isService = services.GetRequiredService<IServiceProviderIsService>();
        var unvalidated = options
            .ValidatedAssemblies.SelectMany(static x => CodeAssembly.Of(x).Types)
            .Where(x => _IsValidated(x) && !isService.IsService(typeof(IValidator<>).MakeGenericType(x)))
            .ToHashSet();

        return (_Sort(unvalidated.Except(options.AllowedTypes)), _Sort(options.AllowedTypes.Except(unvalidated)));
    }

    // Dispatch validates requests only. A by-ref-like type cannot be the argument of IValidator<T>.
    private static bool _IsValidated(Type type)
    {
        return type is { IsAbstract: false, ContainsGenericParameters: false, IsByRefLike: false }
            && _IsReachable(type)
            && type.IsAssignableTo(typeof(IBaseRequest))
            && type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .Any(static x => x.GetGetMethod() is not null && x.GetIndexParameters().Length == 0);
    }

    // Generated code cannot name a private nested or a file-local type, so no handler can be registered for it, and a
    // test could not pass it to AllowWithoutValidator either. The compiler starts the name of a file-local type with '<'.
    private static bool _IsReachable(Type type)
    {
        return type.Name is not ['<', ..]
            && type is { IsNestedPrivate: false, IsNestedFamily: false, IsNestedFamANDAssem: false }
            && (type.DeclaringType is null || _IsReachable(type.DeclaringType));
    }

    private static Type[] _Sort(IEnumerable<Type> types) =>
        [.. types.OrderBy(static x => x.FullName, StringComparer.Ordinal)];
}
