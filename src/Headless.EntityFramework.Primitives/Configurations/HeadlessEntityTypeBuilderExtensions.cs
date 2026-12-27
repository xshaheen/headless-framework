// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Linq.Expressions;
using Headless.Checks;
using Headless.Linq;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Microsoft.EntityFrameworkCore;

/// <summary>Provider-neutral helpers for composing entity query filters.</summary>
public static class HeadlessEntityTypeBuilderExtensions
{
    /// <summary>
    /// Adds an anonymous query filter to an entity type, combining it with any existing anonymous query filter
    /// using a logical AND operation. Unlike <see cref="EntityTypeBuilder{TEntity}.HasQueryFilter(Expression{Func{TEntity, bool}})"/>,
    /// this merges the new filter with the existing one instead of replacing it.
    /// </summary>
    public static EntityTypeBuilder<TEntity> AndHasQueryFilter<TEntity>(
        this EntityTypeBuilder<TEntity> builder,
        Expression<Func<TEntity, bool>> filter
    )
        where TEntity : class
    {
        Argument.IsNotNull(builder);
        Argument.IsNotNull(filter);

        if (
            builder.Metadata.FindDeclaredQueryFilter(filterKey: null) is
            { Expression: Expression<Func<TEntity, bool>> existingFilter }
        )
        {
            filter = existingFilter.And(filter);
        }

        return builder.HasQueryFilter(filter);
    }

    /// <inheritdoc cref="AndHasQueryFilter{TEntity}(EntityTypeBuilder{TEntity},Expression{Func{TEntity,bool}})"/>
    public static void AndHasQueryFilter<TEntity>(
        this EntityTypeBuilder builder,
        Expression<Func<TEntity, bool>> filter
    )
        where TEntity : class
    {
        Argument.IsNotNull(builder);
        Argument.IsNotNull(filter);

        if (
            builder.Metadata.FindDeclaredQueryFilter(filterKey: null) is
            { Expression: Expression<Func<TEntity, bool>> existingFilter }
        )
        {
            filter = existingFilter.And(filter);
        }

        builder.HasQueryFilter(filter);
    }
}
