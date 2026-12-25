// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Reflection;
using FluentValidation;
using Mediator;
using Microsoft.Extensions.DependencyInjection;

namespace Headless.Testing.AspNetCore.Internal;

/// <summary>Compares the Mediator messages of the named assemblies with the validators a host registers.</summary>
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
            .ValidatedAssemblies.SelectMany(static x => x.GetTypes())
            .Where(x => _IsValidated(x) && !isService.IsService(typeof(IValidator<>).MakeGenericType(x)))
            .ToHashSet();

        return (_Sort(unvalidated.Except(options.AllowedTypes)), _Sort(options.AllowedTypes.Except(unvalidated)));
    }

    // The validation behavior runs for messages only. IStreamMessage is no IMessage.
    private static bool _IsValidated(Type type)
    {
        return type is { IsAbstract: false, ContainsGenericParameters: false }
            && type.IsAssignableTo(typeof(IMessage))
            && !type.IsAssignableTo(typeof(INotification))
            && type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .Any(static x => x.GetGetMethod() is not null);
    }

    private static Type[] _Sort(IEnumerable<Type> types) =>
        [.. types.OrderBy(static x => x.FullName, StringComparer.Ordinal)];
}
