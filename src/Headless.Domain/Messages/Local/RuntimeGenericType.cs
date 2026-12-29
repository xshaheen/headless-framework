// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics.CodeAnalysis;

namespace Headless.Domain;

/// <summary>
/// Closes a generic class over a type that only the running application knows. Domain events use it for a payload that no
/// registration names, and this is their only such place: every other handler is reached through a type the compiler saw.
/// </summary>
/// <remarks>It creates an instance and compiles nothing, and its callers keep the answer for each type.</remarks>
internal static class RuntimeGenericType
{
    /// <param name="definition">The generic type definition, whose one type parameter is constrained to a class.</param>
    /// <param name="argument">The reference type to close it over.</param>
    /// <param name="arguments">The arguments of its public constructor.</param>
    [UnconditionalSuppressMessage(
        "Trimming",
        "IL2055",
        Justification = "The type parameter of every definition is constrained to a class only and asks for no members."
    )]
    [UnconditionalSuppressMessage(
        "AOT",
        "IL3050",
        Justification = "Every reference type shares one compiled body. DomainEventRoutes names a closed route, which keeps it. The other caller belongs to EF Core, which is not built ahead of time here."
    )]
    public static T Create<T>(
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] Type definition,
        Type argument,
        params object[] arguments
    ) => (T)Activator.CreateInstance(definition.MakeGenericType(argument), arguments)!;
}
