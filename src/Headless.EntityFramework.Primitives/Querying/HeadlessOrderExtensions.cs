// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Linq.Expressions;
using System.Runtime.CompilerServices;
using Headless.Checks;
using Headless.EntityFramework;
using Headless.Primitives;

namespace Microsoft.EntityFrameworkCore;

/// <summary>
/// Extension members for applying dynamic, string-based or <c>OrderBy</c>-descriptor ordering to an
/// <see cref="IQueryable{T}"/>.
/// </summary>
public static class HeadlessOrderExtensions
{
    extension<T>(IQueryable<T> source)
    {
        /// <summary>
        /// Applies the ordering descriptors from a list, chaining each after the previous using the
        /// appropriate <c>OrderBy</c> / <c>ThenBy</c> variant. An empty list adds no order: a query whose last
        /// operator orders it comes back unchanged, and any other one has no defined order until <c>ThenBy</c>
        /// follows.
        /// </summary>
        /// <param name="orders">Ordered list of sort descriptors to apply.</param>
        /// <returns>An ordered queryable.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="orders"/> is <see langword="null"/>.</exception>
        public IOrderedQueryable<T> OrderBy(List<OrderBy> orders)
        {
            Argument.IsNotNull(orders);

            return source.OrderBy(orders.AsReadOnlySpan());
        }

        /// <summary>
        /// Applies the ordering descriptors from a span, chaining each after the previous using the
        /// appropriate <c>OrderBy</c> / <c>ThenBy</c> variant. An empty span adds no order: a query whose last
        /// operator orders it comes back unchanged, and any other one has no defined order until <c>ThenBy</c>
        /// follows.
        /// </summary>
        /// <param name="orders">Span of sort descriptors to apply.</param>
        /// <returns>An ordered queryable.</returns>
        [OverloadResolutionPriority(1)]
        public IOrderedQueryable<T> OrderBy(params ReadOnlySpan<OrderBy> orders)
        {
            if (orders.IsEmpty)
            {
                // EF Core forgets the earlier order when another OrderBy follows, so an ordered query stays as it is.
                // The static type of the call decides, because every EF Core query implements IOrderedQueryable.
                if (
                    source is IOrderedQueryable<T> ordered
                    && source.Expression is MethodCallExpression call
                    && typeof(IOrderedQueryable<T>).IsAssignableFrom(call.Type)
                )
                {
                    return ordered;
                }

                // A constant is an order EF Core can translate for every type, and ThenBy can build on it.
                return source.OrderBy(static _ => 0);
            }

            var (property, asc) = orders[0];

            var query = asc ? source.OrderBy(property) : source.OrderByDescending(property);

            for (var index = 1; index < orders.Length; ++index)
            {
                query = orders[index].Ascending
                    ? query.ThenBy(orders[index].Property)
                    : query.ThenByDescending(orders[index].Property);
            }

            return query;
        }

        /// <summary>Sorts the elements of a sequence in ascending order.</summary>
        /// <exception cref="InvalidOrderPropertyException">If <paramref name="propertyName"/> is not a valid property name.</exception>
        /// <param name="propertyName">The property name to order by. You can use '.' to access a child property.</param>
        /// <param name="comparer">An <see cref="IComparer{T}"/> to compare keys.</param>
        public IOrderedQueryable<T> OrderBy(string propertyName, IComparer<object>? comparer = null)
        {
            return _CallOrderedQueryable(source, nameof(Queryable.OrderBy), propertyName, comparer);
        }

        /// <summary>Sorts the elements of a sequence in descending order.</summary>
        /// <exception cref="InvalidOrderPropertyException">If <paramref name="propertyName"/> is not a valid property name.</exception>
        /// <param name="propertyName">The property name to order by. You can use '.' to access a child property.</param>
        /// <param name="comparer">An <see cref="IComparer{T}"/> to compare keys.</param>
        public IOrderedQueryable<T> OrderByDescending(string propertyName, IComparer<object>? comparer = null)
        {
            return _CallOrderedQueryable(source, nameof(Queryable.OrderByDescending), propertyName, comparer);
        }
    }

    extension<T>(IOrderedQueryable<T> source)
    {
        /// <summary>Performs a subsequent ordering of the elements in a sequence in ascending order.</summary>
        /// <exception cref="InvalidOrderPropertyException">If <paramref name="propertyName"/> is not a valid property name.</exception>
        /// <param name="propertyName">The property name to order by. You can use '.' to access a child property.</param>
        /// <param name="comparer">An <see cref="IComparer{T}"/> to compare keys.</param>
        public IOrderedQueryable<T> ThenBy(string propertyName, IComparer<object>? comparer = null)
        {
            return _CallOrderedQueryable(source, nameof(Queryable.ThenBy), propertyName, comparer);
        }

        /// <summary>Performs a subsequent ordering of the elements in a sequence in descending order.</summary>
        /// <exception cref="InvalidOrderPropertyException">If <paramref name="propertyName"/> is not a valid property name.</exception>
        /// <param name="propertyName">The property name to order by. You can use '.' to access a child property.</param>
        /// <param name="comparer">An <see cref="IComparer{T}"/> to compare keys.</param>
        public IOrderedQueryable<T> ThenByDescending(string propertyName, IComparer<object>? comparer = null)
        {
            return _CallOrderedQueryable(source, nameof(Queryable.ThenByDescending), propertyName, comparer);
        }
    }

    /// <summary>Builds the Queryable functions using a TSource property name.</summary>
    private static IOrderedQueryable<T> _CallOrderedQueryable<T>(
        IQueryable<T> source,
        string methodName,
        string propertyName,
        IComparer<object>? comparer = null
    )
    {
        var parameterExpression = Expression.Parameter(typeof(T), "x");

        Expression body;

        try
        {
            body = propertyName
                .Split('.')
                .Aggregate<string, Expression>(parameterExpression, Expression.PropertyOrField);
        }
        catch (Exception e)
        {
            throw new InvalidOrderPropertyException($"'{propertyName}' is invalid sorting property.", e);
        }

        if (comparer is not null)
        {
            var comparerType = typeof(IComparer<>).MakeGenericType(body.Type);
            // Generic contravariance on IComparer<in T> does not apply to value types, so adapt IComparer<object>.
            var adaptedComparer = body.Type.IsValueType
                ? Activator.CreateInstance(typeof(ObjectComparerAdapter<>).MakeGenericType(body.Type), comparer)
                : comparer;

            return (IOrderedQueryable<T>)
                source.Provider.CreateQuery(
                    Expression.Call(
                        typeof(Queryable),
                        methodName,
                        [typeof(T), body.Type],
                        source.Expression,
                        Expression.Lambda(body, parameterExpression),
                        Expression.Constant(adaptedComparer, comparerType)
                    )
                );
        }

        return (IOrderedQueryable<T>)
            source.Provider.CreateQuery(
                Expression.Call(
                    typeof(Queryable),
                    methodName,
                    [typeof(T), body.Type],
                    source.Expression,
                    Expression.Lambda(body, parameterExpression)
                )
            );
    }

    private sealed class ObjectComparerAdapter<TKey>(IComparer<object> inner) : IComparer<TKey>
    {
        public int Compare(TKey? x, TKey? y) => inner.Compare(x, y);
    }
}
