// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Query;

namespace Headless.EntityFramework;

/// <summary>Keeps a Headless convention from replacing an app's own query filter that shares its name.</summary>
internal static class HeadlessQueryFilterGuard
{
    /// <summary>
    /// Throws when <paramref name="entity"/> already declares a query filter named <paramref name="filterName"/>
    /// that differs from <paramref name="filter"/>, the filter the convention is about to set.
    /// </summary>
    /// <param name="entity">The entity type the convention sets the filter on.</param>
    /// <param name="filterName">The Headless filter name, one of the <see cref="HeadlessQueryFilters"/> constants.</param>
    /// <param name="filter">The filter the convention is about to set.</param>
    /// <param name="filterDescription">What the filter is for, for the error message, such as "soft-delete".</param>
    /// <exception cref="InvalidOperationException">The app declared its own filter under that name.</exception>
    public static void ThrowIfAppDeclared(
        IReadOnlyEntityType entity,
        string filterName,
        LambdaExpression filter,
        string filterDescription
    )
    {
        // EF Core records a named filter set through the typed EntityTypeBuilder<T>.HasQueryFilter as
        // convention-configured, so setting the Headless filter replaces the app's own filter of the same name, and
        // the configuration source cannot tell the two apart. A same-named filter that differs from the Headless one
        // is therefore the app's: replacing it would silently change the app's queries. One equal to it is the
        // convention's own from an earlier pass over the same model, so setting it again changes nothing.
        if (
            entity.FindDeclaredQueryFilter(filterName) is { } existing
            && !ExpressionEqualityComparer.Instance.Equals(existing.Expression, filter)
        )
        {
            throw new InvalidOperationException(
                $"Entity type '{entity.DisplayName()}' declares its own query filter named '{filterName}', the name "
                    + $"the Headless {filterDescription} filter uses. Give your filter another name: EF Core applies "
                    + "every named filter, so both then apply."
            );
        }
    }
}
