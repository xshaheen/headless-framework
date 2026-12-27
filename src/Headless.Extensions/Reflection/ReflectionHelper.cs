// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Reflection;
using Headless.Checks;

namespace Headless.Reflection;

/// <summary>
/// Helpers for reading attributes from members and inspecting type relationships (nullable, flags enum, generic
/// inheritance, and assignability).
/// </summary>
public static class ReflectionHelper
{
    /// <summary>
    /// Gets the first attribute of type <typeparamref name="TAttribute"/> defined on the member (optionally including
    /// inherited attributes), or <paramref name="defaultValue"/> if none is declared.
    /// </summary>
    /// <typeparam name="TAttribute">Type of the attribute</typeparam>
    /// <param name="memberInfo">MemberInfo</param>
    /// <param name="defaultValue">Default value (null as default)</param>
    /// <param name="inherit">Inherit attribute from base classes</param>
    /// <returns>The matching attribute, or <paramref name="defaultValue"/> when none is found.</returns>
    public static TAttribute? GetFirstOrDefaultAttribute<TAttribute>(
        this MemberInfo memberInfo,
        TAttribute? defaultValue = null,
        bool inherit = true
    )
        where TAttribute : Attribute
    {
        Argument.IsNotNull(memberInfo);

        return memberInfo.GetCustomAttributes<TAttribute>(inherit).FirstOrDefault() ?? defaultValue;
    }

    /// <summary>
    /// Gets the first attribute of type <typeparamref name="TAttribute"/> declared on the member or, failing that, on
    /// the member's declaring type (optionally including inherited attributes), or <paramref name="defaultValue"/> if
    /// none is declared.
    /// </summary>
    /// <typeparam name="TAttribute">Type of the attribute</typeparam>
    /// <param name="memberInfo">MemberInfo</param>
    /// <param name="defaultValue">Default value (null as default)</param>
    /// <param name="inherit">Inherit attribute from base classes</param>
    /// <returns>The matching attribute from the member or its declaring type, or <paramref name="defaultValue"/> when none is found.</returns>
    public static TAttribute? GetSingleAttributeOfMemberOrDeclaringTypeOrDefault<TAttribute>(
        this MemberInfo memberInfo,
        TAttribute? defaultValue = null,
        bool inherit = true
    )
        where TAttribute : class
    {
        Argument.IsNotNull(memberInfo);

        // Use Attribute.GetCustomAttributes so inherit:true walks overridden PropertyInfo and EventInfo hierarchies;
        // MemberInfo.GetCustomAttributes(bool) ignores inherit for properties and events.
        return Attribute.GetCustomAttributes(memberInfo, inherit).OfType<TAttribute>().FirstOrDefault()
            ?? (
                memberInfo.DeclaringType is { } declaringType
                    ? Attribute.GetCustomAttributes(declaringType, inherit).OfType<TAttribute>().FirstOrDefault()
                    : null
            )
            ?? defaultValue;
    }

    /// <summary>
    /// Gets the distinct attributes of type <typeparamref name="TAttribute"/> declared on the member combined with
    /// those declared on the member's declaring type (optionally including inherited attributes).
    /// </summary>
    /// <typeparam name="TAttribute">Type of the attribute</typeparam>
    /// <param name="memberInfo">MemberInfo</param>
    /// <param name="inherit">Inherit attribute from base classes</param>
    /// <returns>The distinct matching attributes from the member and its declaring type.</returns>
    public static IEnumerable<TAttribute> GetAttributesOfMemberOrDeclaringType<TAttribute>(
        this MemberInfo memberInfo,
        bool inherit = true
    )
        where TAttribute : class
    {
        Argument.IsNotNull(memberInfo);

        // Use Attribute.GetCustomAttributes so inherit:true walks overridden PropertyInfo and EventInfo hierarchies.
        var customAttributes = Attribute.GetCustomAttributes(memberInfo, inherit).OfType<TAttribute>();

        var declaringTypeCustomAttributes = memberInfo.DeclaringType is { } declaringType
            ? Attribute.GetCustomAttributes(declaringType, inherit).OfType<TAttribute>()
            : null;

        return declaringTypeCustomAttributes is not null
            ? customAttributes.Concat(declaringTypeCustomAttributes).Distinct()
            : customAttributes;
    }

    /// <summary>Determines whether the type is a closed <see cref="Nullable{T}"/> value type.</summary>
    /// <param name="type">The type to inspect.</param>
    /// <returns><see langword="true"/> if <paramref name="type"/> is <see cref="Nullable{T}"/>; otherwise <see langword="false"/>.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="type"/> is <see langword="null"/>.</exception>
    public static bool IsNullableOfT(this Type type)
    {
        Argument.IsNotNull(type);

        return Nullable.GetUnderlyingType(type) is not null;
    }

    /// <summary>Determines whether <typeparamref name="T"/> is an enum decorated with <see cref="FlagsAttribute"/>.</summary>
    /// <typeparam name="T">The type to inspect.</typeparam>
    /// <returns><see langword="true"/> if <typeparamref name="T"/> is a flags enum; otherwise <see langword="false"/>.</returns>
    public static bool IsFlagsEnum<T>()
    {
        return typeof(T).IsFlagsEnum();
    }

    /// <summary>Determines whether the type is an enum decorated with <see cref="FlagsAttribute"/>.</summary>
    /// <param name="type">The type to inspect.</param>
    /// <returns><see langword="true"/> if <paramref name="type"/> is a flags enum; otherwise <see langword="false"/>.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="type"/> is <see langword="null"/>.</exception>
    public static bool IsFlagsEnum(this Type type)
    {
        Argument.IsNotNull(type);

        return type.IsEnum && type.IsDefined(typeof(FlagsAttribute), inherit: true);
    }

    // Pure function of (child, parent): the generic-inheritance relationship between two types never changes for the
    // lifetime of the process, so memoizing the result avoids re-walking the base-type/interface chain on every call.
    private static readonly ConcurrentDictionary<(Type Child, Type Parent), bool> _IsSubClassOfGenericCache = new();

    /// <summary>
    /// Determines whether <paramref name="child"/> derives from (or implements) the generic type
    /// <paramref name="parent"/>, matching against open generic definitions where applicable.
    /// </summary>
    /// <param name="child">The candidate descendant type.</param>
    /// <param name="parent">The generic base type or interface to test against.</param>
    /// <returns><see langword="true"/> if <paramref name="child"/> is a subclass of <paramref name="parent"/>; otherwise <see langword="false"/>. Returns <see langword="false"/> when the two types are equal.</returns>
    [RequiresUnreferencedCode("Uses Type.GetInterfaces() which is not compatible with trimming.")]
    public static bool IsSubClassOfGeneric(
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.Interfaces)] this Type child,
        Type parent
    )
    {
        Argument.IsNotNull(child);
        Argument.IsNotNull(parent);

        return _IsSubClassOfGenericCache.GetOrAdd((child, parent), static key =>
            _IsSubClassOfGenericCore(key.Child, key.Parent)
        );
    }

    [RequiresUnreferencedCode("Uses Type.GetInterfaces() which is not compatible with trimming.")]
    private static bool _IsSubClassOfGenericCore(
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.Interfaces)] Type child,
        Type parent
    )
    {
        if (child == parent)
        {
            return false;
        }

        if (!parent.IsGenericType)
        {
            return parent.IsAssignableFrom(child);
        }

        if (parent.IsGenericTypeDefinition)
        {
            if (parent.IsInterface)
            {
                if (child.IsGenericType && child.GetGenericTypeDefinition() == parent)
                {
                    return true;
                }

                foreach (var interfaceType in child.GetInterfaces())
                {
                    if (interfaceType.IsGenericType && interfaceType.GetGenericTypeDefinition() == parent)
                    {
                        return true;
                    }
                }

                return false;
            }

            for (var current = child; current is not null && current != typeof(object); current = current.BaseType)
            {
                if (current.IsGenericType && current.GetGenericTypeDefinition() == parent)
                {
                    return true;
                }
            }

            return false;
        }

        if (parent.IsAssignableFrom(child))
        {
            return true;
        }

        var parentDefinition = parent.GetGenericTypeDefinition();

        if (parent.IsInterface)
        {
            if (
                child.IsGenericType
                && child.GetGenericTypeDefinition() == parentDefinition
                && _VerifyGenericArguments(parent, child)
            )
            {
                return true;
            }

            foreach (var interfaceType in child.GetInterfaces())
            {
                if (
                    interfaceType.IsGenericType
                    && interfaceType.GetGenericTypeDefinition() == parentDefinition
                    && _VerifyGenericArguments(parent, interfaceType)
                )
                {
                    return true;
                }
            }

            return false;
        }

        for (var current = child; current is not null && current != typeof(object); current = current.BaseType)
        {
            if (
                current.IsGenericType
                && current.GetGenericTypeDefinition() == parentDefinition
                && _VerifyGenericArguments(parent, current)
            )
            {
                return true;
            }
        }

        return false;
    }

    private static bool _VerifyGenericArguments(Type parent, Type child)
    {
        var childArguments = child.GetGenericArguments();
        var parentArguments = parent.GetGenericArguments();

        if (childArguments.Length != parentArguments.Length)
        {
            return false;
        }

        for (var i = 0; i < childArguments.Length; i++)
        {
            if (childArguments[i] == parentArguments[i])
            {
                continue;
            }

            if (!parentArguments[i].IsAssignableFrom(childArguments[i]))
            {
                return false;
            }
        }

        return true;
    }

    // Pure function of (type, genericType): assignability to an open generic type is stable for the process lifetime,
    // so memoize to avoid re-walking interfaces and the base-type chain on every call.
    private static readonly ConcurrentDictionary<(Type Type, Type GenericType), bool> _IsAssignableToGenericTypeCache =
        new();

    /// <summary>
    /// Determines whether the type is assignable to the open generic type <paramref name="genericType"/>, walking the
    /// type's implemented interfaces and base-type chain.
    /// </summary>
    /// <param name="type">The type to test.</param>
    /// <param name="genericType">The open generic type definition (for example <c>typeof(IList&lt;&gt;)</c>) to test against.</param>
    /// <returns><see langword="true"/> if <paramref name="type"/> is, implements, or inherits a closed form of <paramref name="genericType"/>; otherwise <see langword="false"/>.</returns>
    [RequiresUnreferencedCode("Uses Type.GetInterfaces() which is not compatible with trimming.")]
    public static bool IsAssignableToGenericType(
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.Interfaces)] this Type type,
        Type genericType
    )
    {
        Argument.IsNotNull(type);
        Argument.IsNotNull(genericType);

        return _IsAssignableToGenericTypeCache.GetOrAdd((type, genericType), static key =>
            _IsAssignableToGenericTypeCore(key.Type, key.GenericType)
        );
    }

    [RequiresUnreferencedCode("Uses Type.GetInterfaces() which is not compatible with trimming.")]
    private static bool _IsAssignableToGenericTypeCore(
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.Interfaces)] Type type,
        Type genericType
    )
    {
        while (true)
        {
            // Use Type members directly instead of the redundant GetTypeInfo() round-trip; TypeInfo derives from Type
            // and exposes the same IsGenericType/BaseType/GetInterfaces/GetGenericTypeDefinition surface.
            if (type.IsGenericType && type.GetGenericTypeDefinition() == genericType)
            {
                return true;
            }

            foreach (var interfaceType in type.GetInterfaces())
            {
                if (interfaceType.IsGenericType && interfaceType.GetGenericTypeDefinition() == genericType)
                {
                    return true;
                }
            }

            if (type.BaseType == null)
            {
                return false;
            }

            type = type.BaseType;
        }
    }
}
