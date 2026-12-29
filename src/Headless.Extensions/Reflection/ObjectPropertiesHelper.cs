// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using Headless.Checks;

namespace Headless.Reflection;

/// <summary>
/// Helpers for setting object properties by reflection, including non-public setters (and base-class private setters),
/// with a bounded per-type cache of writable <see cref="PropertyInfo"/> entries.
/// </summary>
public static class ObjectPropertiesHelper
{
    private static readonly ConditionalWeakTable<Type, Dictionary<string, CachedProperty>> _Cache = [];

    private static readonly ConditionalWeakTable<
        Type,
        Dictionary<string, CachedProperty>
    >.CreateValueCallback _CreateMap = _BuildPropertyMap;

    /// <summary>
    /// Sets the property selected by <paramref name="propertySelector"/> to the value produced by
    /// <paramref name="valueFactory"/>, if the property exists and is writable (including non-public setters) and is
    /// not decorated with any of <paramref name="ignoreAttributeTypes"/>.
    /// </summary>
    /// <typeparam name="TObject">The type of the object whose property is set.</typeparam>
    /// <typeparam name="TValue">The type of the property value.</typeparam>
    /// <param name="obj">The object to set the property on. Unboxed value types are rejected because writes would mutate a discarded copy.</param>
    /// <param name="propertySelector">An expression selecting a direct property of <paramref name="obj"/>, for example <c>x =&gt; x.Name</c>.</param>
    /// <param name="valueFactory">Factory producing the value to assign.</param>
    /// <param name="ignoreAttributeTypes">Attribute types that, if applied to the property, cause the set to be skipped.</param>
    /// <returns><see langword="true"/> if the property was found and set; otherwise <see langword="false"/>.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="obj"/>, <paramref name="propertySelector"/>, or <paramref name="valueFactory"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">Thrown when <typeparamref name="TObject"/> is an unboxed value type or the produced value is incompatible with the property type.</exception>
    /// <exception cref="System.Reflection.TargetInvocationException">Thrown when the property's setter throws.</exception>
    [RequiresUnreferencedCode("Uses Type.GetProperties which is not compatible with trimming.")]
    public static bool TrySetProperty<TObject, TValue>(
        TObject obj,
        Expression<Func<TObject, TValue>> propertySelector,
        Func<TValue> valueFactory,
        params Type[] ignoreAttributeTypes
    )
        where TObject : notnull
    {
        Argument.IsNotNull(valueFactory);

        return TrySetProperty(obj, propertySelector, _ => valueFactory(), ignoreAttributeTypes);
    }

    /// <summary>
    /// Sets the property selected by <paramref name="propertySelector"/> to the value produced by
    /// <paramref name="valueFactory"/> (which receives <paramref name="obj"/>), if the property exists and is writable
    /// (including non-public setters) and is not decorated with any of <paramref name="ignoreAttributeTypes"/>.
    /// </summary>
    /// <typeparam name="TObject">The type of the object whose property is set.</typeparam>
    /// <typeparam name="TValue">The type of the property value.</typeparam>
    /// <param name="obj">The object to set the property on. Unboxed value types are rejected because writes would mutate a discarded copy.</param>
    /// <param name="propertySelector">An expression selecting a direct property of <paramref name="obj"/>, for example <c>x =&gt; x.Name</c>.</param>
    /// <param name="valueFactory">Factory producing the value to assign, given the target object.</param>
    /// <param name="ignoreAttributeTypes">Attribute types that, if applied to the property, cause the set to be skipped.</param>
    /// <returns><see langword="true"/> if the property was found and set; otherwise <see langword="false"/>.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="obj"/>, <paramref name="propertySelector"/>, or <paramref name="valueFactory"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">Thrown when <typeparamref name="TObject"/> is an unboxed value type or the produced value is incompatible with the property type.</exception>
    /// <exception cref="System.Reflection.TargetInvocationException">Thrown when the property's setter throws.</exception>
    [RequiresUnreferencedCode("Uses Type.GetProperties which is not compatible with trimming.")]
    public static bool TrySetProperty<TObject, TValue>(
        TObject obj,
        Expression<Func<TObject, TValue>> propertySelector,
        Func<TObject, TValue> valueFactory,
        params Type[]? ignoreAttributeTypes
    )
        where TObject : notnull
    {
        _EnsureMutableReceiver(obj);
        Argument.IsNotNull(propertySelector);
        Argument.IsNotNull(valueFactory);

        var propertyName = _GetPropertyName(propertySelector);

        if (propertyName is null)
        {
            return false;
        }

        var property = _GetCachedProperty(obj.GetType(), propertyName, ignoreAttributeTypes);

        if (property is null)
        {
            return false;
        }

        property.SetValue(obj, valueFactory(obj));

        return true;
    }

    /// <summary>
    /// Sets the named property to the value produced by <paramref name="valueFactory"/>, if the property exists and
    /// is writable (including non-public setters) and is not decorated with any of
    /// <paramref name="ignoreAttributeTypes"/>. Prefer this overload on hot paths: unlike the expression-selector
    /// overloads it builds no expression tree per call.
    /// </summary>
    /// <typeparam name="TObject">The type of the object whose property is set.</typeparam>
    /// <typeparam name="TValue">The type of the property value.</typeparam>
    /// <param name="obj">The object to set the property on. Unboxed value types are rejected because writes would mutate a discarded copy.</param>
    /// <param name="propertyName">The exact (case-sensitive) name of the property to set, for example <c>nameof(X.Name)</c>.</param>
    /// <param name="valueFactory">Factory producing the value to assign.</param>
    /// <param name="ignoreAttributeTypes">Attribute types that, if applied to the property, cause the set to be skipped.</param>
    /// <returns><see langword="true"/> if the property was found and set; otherwise <see langword="false"/>.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="obj"/> or <paramref name="valueFactory"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">Thrown when <typeparamref name="TObject"/> is an unboxed value type or the produced value is incompatible with the property type.</exception>
    /// <exception cref="System.Reflection.TargetInvocationException">Thrown when the property's setter throws.</exception>
    [RequiresUnreferencedCode("Uses Type.GetProperties which is not compatible with trimming.")]
    public static bool TrySetProperty<TObject, TValue>(
        TObject obj,
        string propertyName,
        Func<TValue> valueFactory,
        params Type[]? ignoreAttributeTypes
    )
        where TObject : notnull
    {
        _EnsureMutableReceiver(obj);
        Argument.IsNotNull(valueFactory);

        var property = _GetCachedProperty(obj.GetType(), propertyName, ignoreAttributeTypes);

        if (property is null)
        {
            return false;
        }

        property.SetValue(obj, valueFactory());

        return true;
    }

    /// <summary>
    /// Sets the named property to <paramref name="value"/>, if the property exists and is writable (including
    /// non-public setters) and is not decorated with any of <paramref name="ignoreAttributeTypes"/>. Prefer this
    /// over the <c>Func</c> overloads when the value is already in hand: it builds neither an expression tree nor
    /// a capturing closure per call.
    /// </summary>
    /// <remarks>
    /// Unlike the factory overloads — which invoke the factory only after the property is found — the value here is
    /// evaluated by the caller regardless of whether the property exists. Keep values whose production has an
    /// observable effect or cost (a new <see cref="Guid"/>, a clock read against an auto-advancing provider) on a
    /// factory overload so they stay lazy.
    /// </remarks>
    /// <typeparam name="TObject">The type of the object whose property is set.</typeparam>
    /// <typeparam name="TValue">The type of the property value.</typeparam>
    /// <param name="obj">The object to set the property on. Unboxed value types are rejected because writes would mutate a discarded copy.</param>
    /// <param name="propertyName">The exact (case-sensitive) name of the property to set, for example <c>nameof(X.Name)</c>.</param>
    /// <param name="value">The value to assign.</param>
    /// <param name="ignoreAttributeTypes">Attribute types that, if applied to the property, cause the set to be skipped.</param>
    /// <returns><see langword="true"/> if the property was found and set; otherwise <see langword="false"/>.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="obj"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">Thrown when <typeparamref name="TObject"/> is an unboxed value type or <paramref name="value"/> is incompatible with the property type.</exception>
    /// <exception cref="System.Reflection.TargetInvocationException">Thrown when the property's setter throws.</exception>
    [RequiresUnreferencedCode("Uses Type.GetProperties which is not compatible with trimming.")]
    public static bool TrySetPropertyValue<TObject, TValue>(
        TObject obj,
        string propertyName,
        TValue value,
        params Type[]? ignoreAttributeTypes
    )
        where TObject : notnull
    {
        _EnsureMutableReceiver(obj);

        var property = _GetCachedProperty(obj.GetType(), propertyName, ignoreAttributeTypes);

        if (property is null)
        {
            return false;
        }

        property.SetValue(obj, value);

        return true;
    }

    /// <summary>
    /// Sets the named property to <see langword="null"/>, if the property exists, is writable (including non-public
    /// setters), is of a nullable type, and is not decorated with any of <paramref name="ignoreAttributeTypes"/>.
    /// </summary>
    /// <typeparam name="TObject">The type of the object whose property is set.</typeparam>
    /// <param name="obj">The object to set the property on. Unboxed value types are rejected because writes would mutate a discarded copy.</param>
    /// <param name="propertyName">The exact (case-sensitive) name of the property to set.</param>
    /// <param name="ignoreAttributeTypes">Attribute types that, if applied to the property, cause the set to be skipped.</param>
    /// <returns><see langword="true"/> if the property was found, is nullable, and was set to <see langword="null"/>; otherwise <see langword="false"/>.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="obj"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">Thrown when <typeparamref name="TObject"/> is an unboxed value type.</exception>
    /// <exception cref="System.Reflection.TargetInvocationException">Thrown when the property's setter throws.</exception>
    [RequiresUnreferencedCode("Uses Type.GetProperties which is not compatible with trimming.")]
    public static bool TrySetPropertyToNull<TObject>(
        TObject obj,
        string propertyName,
        params Type[] ignoreAttributeTypes
    )
        where TObject : notnull
    {
        _EnsureMutableReceiver(obj);

        var property = _GetCachedProperty(obj.GetType(), propertyName, ignoreAttributeTypes);

        if (property?.PropertyType.IsNullableType() is true)
        {
            property.SetValue(obj, value: null);

            return true;
        }

        return false;
    }

    /// <summary>
    /// Sets the named property to the value produced by <paramref name="valueFactory"/> (which receives
    /// <paramref name="obj"/>), if the property exists and is writable (including non-public setters) and is not
    /// decorated with any of <paramref name="ignoreAttributeTypes"/>. Prefer this overload on hot paths: unlike the
    /// expression-selector overloads it builds no expression tree per call.
    /// </summary>
    /// <typeparam name="TObject">The type of the object whose property is set.</typeparam>
    /// <typeparam name="TValue">The type of the property value.</typeparam>
    /// <param name="obj">The object to set the property on. Unboxed value types are rejected because writes would mutate a discarded copy.</param>
    /// <param name="propertyName">The exact (case-sensitive) name of the property to set, for example <c>nameof(X.Name)</c>.</param>
    /// <param name="valueFactory">Factory producing the value to assign, given the target object.</param>
    /// <param name="ignoreAttributeTypes">Attribute types that, if applied to the property, cause the set to be skipped.</param>
    /// <returns><see langword="true"/> if the property was found and set; otherwise <see langword="false"/>.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="obj"/> or <paramref name="valueFactory"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">Thrown when <typeparamref name="TObject"/> is an unboxed value type or the produced value is incompatible with the property type.</exception>
    /// <exception cref="System.Reflection.TargetInvocationException">Thrown when the property's setter throws.</exception>
    [RequiresUnreferencedCode("Uses Type.GetProperties which is not compatible with trimming.")]
    public static bool TrySetProperty<TObject, TValue>(
        TObject obj,
        string propertyName,
        Func<TObject, TValue> valueFactory,
        params Type[]? ignoreAttributeTypes
    )
        where TObject : notnull
    {
        _EnsureMutableReceiver(obj);
        Argument.IsNotNull(valueFactory);

        var property = _GetCachedProperty(obj.GetType(), propertyName, ignoreAttributeTypes);

        if (property is null)
        {
            return false;
        }

        property.SetValue(obj, valueFactory(obj));

        return true;
    }

    private static void _EnsureMutableReceiver<TObject>(TObject obj)
        where TObject : notnull
    {
        Argument.IsNotNull(obj);

        if (typeof(TObject).IsValueType)
        {
            throw new ArgumentException(
                "Cannot set a property on an unboxed value type passed by value; box the value as object first.",
                nameof(obj)
            );
        }
    }

    [RequiresUnreferencedCode("Uses Type.GetProperties which is not compatible with trimming.")]
    private static CachedProperty? _GetCachedProperty(
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)] Type objType,
        string propertyName,
        Type[]? ignoreAttrs
    )
    {
        if (string.IsNullOrEmpty(propertyName))
        {
            return null;
        }

        var map = _Cache.GetValue(objType, _CreateMap);

        if (!map.TryGetValue(propertyName, out var cached))
        {
            return null;
        }

        if (ignoreAttrs is { Length: > 0 })
        {
            foreach (var attr in ignoreAttrs)
            {
                if (attr is not null && cached.Property.IsDefined(attr, inherit: true))
                {
                    return null;
                }
            }
        }

        return cached;
    }

    [RequiresUnreferencedCode("Uses Type.GetProperties which is not compatible with trimming.")]
    private static Dictionary<string, CachedProperty> _BuildPropertyMap(
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)] Type objType
    )
    {
        var properties = objType.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static);
        var map = new Dictionary<string, CachedProperty>(properties.Length, StringComparer.Ordinal);

        foreach (var propertyInfo in properties)
        {
            if (propertyInfo.GetIndexParameters().Length != 0 || map.ContainsKey(propertyInfo.Name))
            {
                continue;
            }

            var resolved = _ResolveWritableProperty(objType, propertyInfo);

            if (resolved is not null)
            {
                map[propertyInfo.Name] = resolved;
            }
        }

        return map;
    }

    [RequiresUnreferencedCode("Uses Type.GetProperty which is not compatible with trimming.")]
    private static CachedProperty? _ResolveWritableProperty(Type objType, PropertyInfo propertyInfo)
    {
        var setMethod = propertyInfo.GetSetMethod(nonPublic: true);

        if (setMethod is null && propertyInfo.DeclaringType is { } declaringType && declaringType != objType)
        {
            // A PropertyInfo reflected on a derived type hides a base class's private setter; re-query on the
            // declaring type so inherited private set/init properties remain writable.
            var declaredProperty = declaringType.GetProperty(
                propertyInfo.Name,
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly
            );

            if (declaredProperty is not null)
            {
                setMethod = declaredProperty.GetSetMethod(nonPublic: true);

                if (setMethod is not null)
                {
                    propertyInfo = declaredProperty;
                }
            }
        }

        return setMethod is null ? null : new CachedProperty(propertyInfo, setMethod);
    }

    /// <summary>
    /// A resolved writable property plus a lazily compiled open setter delegate: assignment through the compiled
    /// delegate is roughly an order of magnitude cheaper than <see cref="PropertyInfo.SetValue(object?, object?)"/>,
    /// which matters because the ORM save pipeline stamps several properties per entity per save.
    /// </summary>
    private sealed class CachedProperty(PropertyInfo property, MethodInfo setMethod)
    {
        // The benign publication race compiles the same delegate twice at worst.
        private Action<object, object?>? _compiledSetter;

        public PropertyInfo Property { get; } = property;

        public Type PropertyType => Property.PropertyType;

        public void SetValue(object obj, object? value)
        {
            _ValidateValue(value);

            // Value-type receivers keep reflection SetValue (a compiled unbox-assign would mutate a copy),
            // and static setters keep it too (Expression.Call rejects an instance expression for them).
            if (Property.DeclaringType?.IsValueType != false || setMethod.IsStatic)
            {
                Property.SetValue(obj, value);

                return;
            }

            var setter = _compiledSetter ??= _CompileSetter(Property, setMethod);

            try
            {
                setter(obj, value);
            }
            catch (Exception e)
            {
                // Preserve the documented PropertyInfo.SetValue contract: setter faults surface wrapped.
                throw new TargetInvocationException(e);
            }
        }

        private void _ValidateValue(object? value)
        {
            if (value is null)
            {
                if (!PropertyType.IsNullableType())
                {
                    throw new ArgumentException(
                        $"Cannot assign null to non-nullable property '{Property.Name}' of type '{PropertyType}'.",
                        nameof(value)
                    );
                }

                return;
            }

            if (!PropertyType.IsInstanceOfType(value))
            {
                throw new ArgumentException(
                    $"Value of type '{value.GetType()}' cannot be assigned to property '{Property.Name}' of type '{PropertyType}'.",
                    nameof(value)
                );
            }
        }

        private static Action<object, object?> _CompileSetter(PropertyInfo property, MethodInfo setMethod)
        {
            var objParam = Expression.Parameter(typeof(object), "obj");
            var valueParam = Expression.Parameter(typeof(object), "value");

            var body = Expression.Call(
                Expression.Convert(objParam, setMethod.DeclaringType!),
                setMethod,
                Expression.Convert(valueParam, property.PropertyType)
            );

            return Expression.Lambda<Action<object, object?>>(body, objParam, valueParam).Compile();
        }
    }

    private static string? _GetPropertyName(LambdaExpression propertySelector)
    {
        var memberExpression = propertySelector.Body.NodeType switch
        {
            ExpressionType.Convert => (propertySelector.Body as UnaryExpression)?.Operand as MemberExpression,
            ExpressionType.MemberAccess => propertySelector.Body as MemberExpression,
            _ => null,
        };

        if (memberExpression is not { Member: PropertyInfo property })
        {
            return null;
        }

        var parameter = propertySelector.Parameters[0];

        if (memberExpression.Expression is null)
        {
            return property.DeclaringType?.IsAssignableFrom(parameter.Type) is true ? property.Name : null;
        }

        var receiver = memberExpression.Expression is UnaryExpression { NodeType: ExpressionType.Convert } convert
            ? convert.Operand
            : memberExpression.Expression;

        return ReferenceEquals(receiver, parameter) ? property.Name : null;
    }
}
