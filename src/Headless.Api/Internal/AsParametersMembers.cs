// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Reflection;
using Microsoft.AspNetCore.Http;

namespace Headless.Api;

/// <summary>Finds the members ASP.NET Core binds for a type marked with <see cref="AsParametersAttribute"/>.</summary>
internal static class AsParametersMembers
{
    // The parameters of the only constructor, or the settable properties when a parameterless one exists. A constructor
    // parameter's attributes are read from the property it initializes too, where a record declares them.
    public static IEnumerable<(ICustomAttributeProvider Attributes, Type Type, string Name)> Of(Type type)
    {
        var properties = type.GetProperties(BindingFlags.Public | BindingFlags.Instance);

        if (IsConstructed(type))
        {
            foreach (var parameter in type.GetConstructors()[0].GetParameters())
            {
                var property = Initialized(properties, parameter);

                yield return (
                    property is null ? parameter : new CombinedAttributes(parameter, property),
                    parameter.ParameterType,
                    property?.Name ?? parameter.Name!
                );
            }

            yield break;
        }

        foreach (var property in properties.Where(IsSettable))
        {
            yield return (property, property.PropertyType, property.Name);
        }
    }

    /// <summary>Whether binding creates <paramref name="type"/> through a constructor that takes its values.</summary>
    public static bool IsConstructed(Type type) =>
        type.GetConstructors() is [var constructor] && constructor.GetParameters().Length > 0;

    /// <summary>Finds the property a constructor parameter initializes, as ASP.NET Core does: by name, ignoring case.</summary>
    public static PropertyInfo? Initialized(PropertyInfo[] properties, ParameterInfo parameter) =>
        Array.Find(properties, x => string.Equals(x.Name, parameter.Name, StringComparison.OrdinalIgnoreCase));

    /// <summary>Whether binding can assign <paramref name="property"/> after it creates the object.</summary>
    public static bool IsSettable(PropertyInfo property) =>
        property.GetSetMethod() is not null && property.GetIndexParameters().Length == 0;

    private sealed class CombinedAttributes(ICustomAttributeProvider first, ICustomAttributeProvider second)
        : ICustomAttributeProvider
    {
        public object[] GetCustomAttributes(bool inherit) =>
            [.. first.GetCustomAttributes(inherit), .. second.GetCustomAttributes(inherit)];

        public object[] GetCustomAttributes(Type attributeType, bool inherit) =>
            [
                .. first.GetCustomAttributes(attributeType, inherit),
                .. second.GetCustomAttributes(attributeType, inherit),
            ];

        public bool IsDefined(Type attributeType, bool inherit) =>
            first.IsDefined(attributeType, inherit) || second.IsDefined(attributeType, inherit);
    }
}
