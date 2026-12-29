// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Headless.EntityFramework;

/// <summary>
/// Translates between the ambient tenant id, which is always a string, and the CLR value of a tenant property, which
/// may be a strongly typed key whose value converter stores that string.
/// </summary>
internal sealed class HeadlessTenantKey
{
    private static readonly MethodInfo _AreEqualMethod = typeof(HeadlessTenantKey).GetMethod(
        nameof(_AreEqual),
        BindingFlags.NonPublic | BindingFlags.Static
    )!;

    private readonly IReadOnlyProperty _property;
    private readonly ValueConverter? _converter;
    private readonly object? _unsetKey;

    public HeadlessTenantKey(IProperty property)
    {
        _property = property;

        if (property.ClrType == typeof(string))
        {
            return;
        }

        // HasConversion<string>() names only the provider type; EF Core picks the converter with the type mapping.
        _converter = property.GetValueConverter() ?? property.GetTypeMapping().Converter;

        if (_converter?.ProviderClrType != typeof(string))
        {
            throw new InvalidOperationException(GetUnsupportedTypeMessage(property));
        }

        // A struct key has no null, so its default value is what "no tenant assigned" looks like.
        var keyType = Nullable.GetUnderlyingType(property.ClrType) ?? property.ClrType;
        _unsetKey = keyType.IsValueType ? RuntimeHelpers.GetUninitializedObject(keyType) : null;
    }

    /// <summary>
    /// Treats empty or whitespace tenant identifiers as no tenant while preserving non-blank values verbatim.
    /// </summary>
    public static string? NormalizeTenantId(string? tenantId) => string.IsNullOrWhiteSpace(tenantId) ? null : tenantId;

    /// <summary>Whether <paramref name="property"/> is a string, or converts to one for storage.</summary>
    public static bool IsSupported(IReadOnlyProperty property)
    {
        return property.ClrType == typeof(string)
            || (property.GetValueConverter()?.ProviderClrType ?? property.GetProviderClrType()) == typeof(string);
    }

    public static string GetUnsupportedTypeMessage(IReadOnlyProperty property)
    {
        return $"Tenant property '{property.DeclaringType.Name}.{property.Name}' must be a string, or have a value "
            + "converter that stores a string.";
    }

    /// <summary>
    /// Compares a tenant property with a tenant key. <see cref="Expression.Equal(Expression, Expression)"/> alone
    /// rejects a struct that declares no equality operator, and a non-nullable struct has no null to compare with.
    /// </summary>
    public static Expression CreateEquality(Expression property, Expression key)
    {
        if (Nullable.GetUnderlyingType(key.Type) is not { } structType)
        {
            return Expression.Equal(property, key);
        }

        return Expression.Equal(
            property.Type == key.Type ? property : Expression.Convert(property, key.Type),
            key,
            liftToNull: false,
            _AreEqualMethod.MakeGenericMethod(structType)
        );
    }

    /// <summary>The key's type with null allowed, so a missing tenant stays distinct from every key.</summary>
    public static Type GetNullableKeyType(IReadOnlyProperty property)
    {
        var type = property.ClrType;

        return type.IsValueType && Nullable.GetUnderlyingType(type) is null
            ? typeof(Nullable<>).MakeGenericType(type)
            : type;
    }

    /// <summary>
    /// The tenant id a key stores, or <see langword="null"/> when the key is null or a struct's default value.
    /// </summary>
    public string? ToTenantId(object? key)
    {
        if (_converter is null)
        {
            return (string?)key;
        }

        return key is null || key.Equals(_unsetKey) ? null : (string?)_converter.ConvertToProvider(key);
    }

    /// <summary>
    /// The key for <paramref name="tenantId"/>. A key that does not store exactly that id is refused: a converter
    /// that normalizes, truncates, or maps an id to null would otherwise read or write another tenant's rows.
    /// </summary>
    /// <exception cref="InvalidOperationException">The id does not convert to a key that stores it unchanged.</exception>
    public object? ToKey(string? tenantId)
    {
        if (_converter is null || tenantId is null)
        {
            return tenantId;
        }

        object? key;
        string? storedTenantId;

        try
        {
            key = _converter.ConvertFromProvider(tenantId);
            storedTenantId = ToTenantId(key);
        }
        catch (Exception e)
        {
            throw new InvalidOperationException(_GetConversionMessage("could not be converted to"), e);
        }

        if (!string.Equals(storedTenantId, tenantId, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(_GetConversionMessage("is not stored unchanged by"));
        }

        return key;
    }

    private string _GetConversionMessage(string failure)
    {
        return $"The current tenant id {failure} the key type '{_property.ClrType.Name}' of tenant property "
            + $"'{_property.DeclaringType.Name}.{_property.Name}'. The property's value converter must map every "
            + "tenant id to a key and back to the same string.";
    }

    // Never invoked: EF Core translates the comparison node, and the node only needs a method to be well formed.
    private static bool _AreEqual<TKey>(TKey left, TKey right)
        where TKey : struct
    {
        return EqualityComparer<TKey>.Default.Equals(left, right);
    }
}
