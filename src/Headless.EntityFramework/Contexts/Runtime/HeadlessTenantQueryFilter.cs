// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Linq.Expressions;
using System.Reflection;
using Headless.MultiTenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Headless.EntityFramework;

/// <summary>
/// The single source of the tenant value that tenant query filters compare against. Filters call it through
/// <see cref="CreateTenantAccess"/> so every tenant-aware filter shares one read-guard decision.
/// </summary>
internal static class HeadlessTenantQueryFilter
{
    private static readonly MethodInfo _GetTenantIdMethod = ((Func<DbContext, bool, string?>)GetTenantId).Method;

    private static readonly MethodInfo _GetTenantKeyMethod = typeof(HeadlessTenantQueryFilter).GetMethod(
        nameof(GetTenantKey),
        BindingFlags.NonPublic | BindingFlags.Static
    )!;

    /// <summary>
    /// Builds the filter expression that yields the executing context's tenant, as the CLR type of
    /// <paramref name="property"/> with null allowed. The model is cached per context type, so only
    /// <paramref name="required"/> is baked in; the guard state is read on every execution.
    /// </summary>
    /// <param name="db">
    /// The context the model is being built for. EF replaces this constant with the executing context and
    /// evaluates the call client-side as a query parameter, so a guard failure surfaces when the query runs.
    /// </param>
    /// <param name="property">The tenant property the filter compares with the tenant.</param>
    /// <param name="required">Whether the tenant column is required, which makes a missing tenant a guard failure.</param>
    public static Expression CreateTenantAccess(DbContext db, IReadOnlyProperty property, bool required)
    {
        // EF replaces only a constant whose static type the executing context derives from. Typed as the building
        // context, it would keep that context's tenant when another context type shares the model.
        var context = Expression.Constant(db, typeof(DbContext));

        if (property.ClrType == typeof(string))
        {
            return Expression.Call(_GetTenantIdMethod, context, Expression.Constant(required));
        }

        return Expression.Call(
            _GetTenantKeyMethod.MakeGenericMethod(HeadlessTenantKey.GetNullableKeyType(property)),
            context,
            Expression.Constant(property.DeclaringType.Name),
            Expression.Constant(required)
        );
    }

    /// <summary>
    /// The executing context's tenant as a typed key. The converter is read from the finished model, because the
    /// model being built has no type mappings yet.
    /// </summary>
    internal static TKey? GetTenantKey<TKey>(DbContext db, string entityTypeName, bool required)
    {
        var tenantId = GetTenantId(db, required);
        var entityType = db.Model.FindEntityType(entityTypeName)!;

        return (TKey?)HeadlessTenantPlan.For(entityType).TenantKey!.ToKey(tenantId);
    }

    internal static string? GetTenantId(DbContext db, bool required)
    {
        var context = (IHeadlessDbContext)db;
        var tenantId = HeadlessTenantKey.NormalizeTenantId(context.TenantId);

        if (
            required
            && tenantId is null
            && (
                db is IHeadlessDbContextRuntimeOwner owner
                    ? owner.Runtime.IsGuardReadsEnabled
                    : context.ServiceProvider.GetRequiredService<IOptions<TenantGuardOptions>>().Value.GuardReads
            )
        )
        {
            throw new MissingTenantContextException(
                $"A query over a tenant-owned entity of '{db.GetType().Name}' requires an ambient tenant. Set one "
                    + "with ICurrentTenant.Change(tenantId), or call IgnoreMultiTenancyFilter() for a deliberate "
                    + "cross-tenant read."
            );
        }

        return tenantId;
    }
}
