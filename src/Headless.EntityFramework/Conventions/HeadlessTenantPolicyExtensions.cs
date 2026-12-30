// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Domain;
using Headless.EntityFramework;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Microsoft.EntityFrameworkCore;

/// <summary>Declares and reads hierarchy-wide tenant ownership.</summary>
public static class HeadlessTenantPolicyExtensions
{
    /// <summary>
    /// Includes a hierarchy in tenant isolation, using a mapped or shadow property that is a string, or a strongly
    /// typed key whose value converter stores a string.
    /// </summary>
    /// <exception cref="ArgumentException">The property name is empty or whitespace.</exception>
    public static EntityTypeBuilder IsTenantOwned(this EntityTypeBuilder builder, string propertyName = "TenantId")
    {
        Argument.IsNotNullOrWhiteSpace(propertyName);
        builder.HasAnnotation(HeadlessModelAnnotations.Tenancy.IsOwned, value: true);
        return builder.HasAnnotation(HeadlessModelAnnotations.Tenancy.PropertyName, propertyName);
    }

    /// <summary>
    /// Includes a hierarchy in tenant isolation, using a mapped or shadow property that is a string, or a strongly
    /// typed key whose value converter stores a string.
    /// </summary>
    /// <exception cref="ArgumentException">The property name is empty or whitespace.</exception>
    public static EntityTypeBuilder<TEntity> IsTenantOwned<TEntity>(
        this EntityTypeBuilder<TEntity> builder,
        string propertyName = "TenantId"
    )
        where TEntity : class
    {
        IsTenantOwned((EntityTypeBuilder)builder, propertyName);
        return builder;
    }

    /// <summary>Explicitly excludes a root and its hierarchy from tenant isolation.</summary>
    public static EntityTypeBuilder IsNotTenantOwned(this EntityTypeBuilder builder)
    {
        builder.Metadata.RemoveAnnotation(HeadlessModelAnnotations.Tenancy.PropertyName);
        return builder.HasAnnotation(HeadlessModelAnnotations.Tenancy.IsOwned, value: false);
    }

    /// <summary>Explicitly excludes a root and its hierarchy from tenant isolation.</summary>
    public static EntityTypeBuilder<TEntity> IsNotTenantOwned<TEntity>(this EntityTypeBuilder<TEntity> builder)
        where TEntity : class
    {
        IsNotTenantOwned((EntityTypeBuilder)builder);
        return builder;
    }

    /// <summary>Returns whether the root policy includes this entity, including owned dependents.</summary>
    public static bool IsTenantOwned(this IReadOnlyEntityType entityType)
    {
        var root = entityType.GetTenantOwnerEntityType();
        return root[HeadlessModelAnnotations.Tenancy.IsOwned] as bool? ?? IsMultiTenantType(root.ClrType);
    }

    /// <summary>Returns the tenant property name on the owning root, or null for an excluded entity.</summary>
    public static string? GetTenantPropertyName(this IReadOnlyEntityType entityType)
    {
        var root = entityType.GetTenantOwnerEntityType();
        return root.IsTenantOwned()
            ? root[HeadlessModelAnnotations.Tenancy.PropertyName] as string ?? nameof(IMultiTenant.TenantId)
            : null;
    }

    /// <summary>Returns the hierarchy root that supplies this entity's tenant policy.</summary>
    public static IReadOnlyEntityType GetTenantOwnerEntityType(this IReadOnlyEntityType entityType)
    {
        var root = entityType.GetRootType();
        while (root.FindOwnership() is { } ownership)
        {
            root = ownership.PrincipalEntityType.GetRootType();
        }

        return root;
    }

    internal static bool IsMultiTenantType(Type clrType)
    {
        if (typeof(IMultiTenant).IsAssignableFrom(clrType))
        {
            return true;
        }

        if (clrType.IsGenericType && clrType.GetGenericTypeDefinition() == typeof(IMultiTenant<>))
        {
            return true;
        }

        foreach (var iface in clrType.GetInterfaces())
        {
            if (iface.IsGenericType && iface.GetGenericTypeDefinition() == typeof(IMultiTenant<>))
            {
                return true;
            }
        }

        return false;
    }

    internal static Type? FindMultiTenantKeyType(Type clrType)
    {
        if (clrType.IsGenericType && clrType.GetGenericTypeDefinition() == typeof(IMultiTenant<>))
        {
            return clrType.GetGenericArguments()[0];
        }

        Type? keyType = null;

        foreach (var iface in clrType.GetInterfaces())
        {
            if (!iface.IsGenericType || iface.GetGenericTypeDefinition() != typeof(IMultiTenant<>))
            {
                continue;
            }

            var candidate = iface.GetGenericArguments()[0];

            // Prefer a strongly typed key over string when a type implements both IMultiTenant and IMultiTenant<T>.
            if (keyType is null || keyType == typeof(string))
            {
                keyType = candidate;
            }
        }

        return keyType;
    }
}
