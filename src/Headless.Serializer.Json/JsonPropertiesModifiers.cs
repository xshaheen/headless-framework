// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Linq.Expressions;
using System.Reflection;
using System.Text.Json.Serialization.Metadata;
using Headless.Checks;

namespace Headless.Serializer.Modifiers;

/// <summary>
/// Factory for <c>System.Text.Json</c> type-info modifier delegates that adjust property visibility for
/// <typeparamref name="TClass"/> at serialization contract build time.
/// </summary>
/// <remarks>
/// The returned <see cref="Action{T}"/> delegates are designed to be added to
/// <see cref="System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver.Modifiers"/> (or an equivalent
/// resolver) so that property adjustments are applied once during options warm-up rather than on every
/// serialize/deserialize call.
/// </remarks>
/// <typeparam name="TClass">The class whose serialization contract is being modified.</typeparam>
#pragma warning disable CA1000 // Do not declare static members on generic types
public static class JsonPropertiesModifiers<TClass>
    where TClass : class
{
    /// <summary>
    /// Creates a type-info modifier that removes the property or field selected by <paramref name="propertySelector"/>
    /// from the JSON contract of <typeparamref name="TClass"/>, causing it to be neither serialized nor
    /// deserialized.
    /// </summary>
    /// <typeparam name="TProperty">The property type (inferred).</typeparam>
    /// <param name="propertySelector">A strongly-typed expression identifying the property or field to ignore.</param>
    /// <returns>
    /// A modifier delegate suitable for <see cref="System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver.Modifiers"/>.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="propertySelector"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="propertySelector"/> does not select a direct member of <typeparamref name="TClass"/>.</exception>
    public static Action<JsonTypeInfo> CreateIgnorePropertyModifyAction<TProperty>(
        Expression<Func<TClass, TProperty>> propertySelector
    )
    {
        var memberName = _ExtractMemberName(propertySelector);

        return jsonTypeInfo =>
        {
            if (jsonTypeInfo.Type != typeof(TClass))
            {
                return;
            }

            _RemoveAll(jsonTypeInfo.Properties, x =>
                x.AttributeProvider is MemberInfo memberInfo
                && string.Equals(memberInfo.Name, memberName, StringComparison.Ordinal)
            );
        };
    }

    /// <summary>
    /// Creates a type-info modifier that enables deserialization of a property that has a non-public setter,
    /// by locating the setter via reflection and injecting it into the JSON contract for <typeparamref name="TClass"/>.
    /// </summary>
    /// <remarks>
    /// The modifier is a no-op when the property already has a public setter, or when the property has no setter
    /// (including getter-only properties). Non-public setters declared on base types are resolved on their declaring type.
    /// </remarks>
    /// <typeparam name="TProperty">The property type (inferred).</typeparam>
    /// <param name="propertySelector">A strongly-typed expression identifying the property whose setter to expose.</param>
    /// <returns>
    /// A modifier delegate suitable for <see cref="System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver.Modifiers"/>.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="propertySelector"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="propertySelector"/> does not select a direct member of <typeparamref name="TClass"/>.</exception>
    public static Action<JsonTypeInfo> CreateIncludeNonPublicPropertiesModifyAction<TProperty>(
        Expression<Func<TClass, TProperty>> propertySelector
    )
    {
        var memberName = _ExtractMemberName(propertySelector);

        return jsonTypeInfo =>
        {
            if (jsonTypeInfo.Type != typeof(TClass))
            {
                return;
            }

            var propertyJsonInfo = jsonTypeInfo.Properties.FirstOrDefault(x =>
                x.AttributeProvider is PropertyInfo memberInfo
                && string.Equals(memberInfo.Name, memberName, StringComparison.Ordinal)
                && x.Set is null
            );

            if (propertyJsonInfo?.AttributeProvider is not PropertyInfo clrProperty)
            {
                return;
            }

            var settableProperty = _ResolveSettableProperty(clrProperty);

            if (settableProperty is not null)
            {
                propertyJsonInfo.Set = settableProperty.SetValue;
            }
        };
    }

    private static string _ExtractMemberName<TProperty>(Expression<Func<TClass, TProperty>> propertySelector)
    {
        Argument.IsNotNull(propertySelector);

        var body = propertySelector.Body;

        while (body is UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked } unary)
        {
            body = unary.Operand;
        }

        if (body is MemberExpression { Member: var member, Expression: var target })
        {
            while (
                target is UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked } unary
            )
            {
                target = unary.Operand;
            }

            if (target == propertySelector.Parameters[0])
            {
                return member.Name;
            }
        }

        throw new ArgumentException(
            "Expression must select a direct member of the target type.",
            nameof(propertySelector)
        );
    }

    private static PropertyInfo? _ResolveSettableProperty(PropertyInfo propertyInfo)
    {
        if (propertyInfo.GetSetMethod(nonPublic: true) is not null)
        {
            return propertyInfo;
        }

        // A private setter declared on a base class is not exposed on the PropertyInfo reflected from a derived type,
        // so re-query the declaring type directly before treating the property as getter-only.
        if (propertyInfo.DeclaringType is { } declaringType && declaringType != propertyInfo.ReflectedType)
        {
            var declared = declaringType.GetProperty(
                propertyInfo.Name,
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly
            );

            if (declared?.GetSetMethod(nonPublic: true) is not null)
            {
                return declared;
            }
        }

        return null;
    }

    private static void _RemoveAll<T>(ICollection<T> source, Func<T, bool> predicate)
    {
        var itemsToBeRemoved = source.Where(predicate).ToList();

        foreach (var item in itemsToBeRemoved)
        {
            source.Remove(item);
        }
    }
}
