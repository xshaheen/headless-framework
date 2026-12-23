// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Frozen;
using System.Diagnostics.CodeAnalysis;
using System.Linq.Expressions;
using System.Reflection;
using Headless.Checks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Query;

namespace Headless.EntityFramework.Internal;

/// <summary>
/// Turns a row-lock operator into the tag the provider's SQL generator reads, and refuses every query whose lock would
/// miss the rows the caller asked for. It runs once per compiled query, not once per execution.
/// </summary>
/// <param name="engine">The engine name used in messages.</param>
/// <param name="generatorFactoryType">The SQL generator factory that must be active for the tag to become a lock.</param>
/// <param name="strengths">The lock strengths the engine has.</param>
internal sealed class RowLockQueryInterceptor(
    string engine,
    Type generatorFactoryType,
    params RowLockStrength[] strengths
) : IQueryExpressionInterceptor
{
    // Operators that keep one result row per row of the queried table, so that table stays the one the lock names.
    private static readonly FrozenSet<string> _BeforeLock = FrozenSet.ToFrozenSet(
        [
            nameof(Queryable.Where),
            nameof(Queryable.OrderBy),
            nameof(Queryable.OrderByDescending),
            nameof(Queryable.ThenBy),
            nameof(Queryable.ThenByDescending),
            nameof(Queryable.Skip),
            nameof(Queryable.Take),
            nameof(Queryable.OfType),
            nameof(Queryable.Cast),
            nameof(EntityFrameworkQueryableExtensions.Include),
            nameof(EntityFrameworkQueryableExtensions.ThenInclude),
            nameof(EntityFrameworkQueryableExtensions.AsTracking),
            nameof(EntityFrameworkQueryableExtensions.AsNoTracking),
            nameof(EntityFrameworkQueryableExtensions.AsNoTrackingWithIdentityResolution),
            nameof(EntityFrameworkQueryableExtensions.IgnoreQueryFilters),
            nameof(EntityFrameworkQueryableExtensions.IgnoreAutoIncludes),
            nameof(EntityFrameworkQueryableExtensions.TagWith),
            nameof(EntityFrameworkQueryableExtensions.TagWithCallSite),
            nameof(RelationalQueryableExtensions.AsSingleQuery),
        ],
        StringComparer.Ordinal
    );

    // The locked table stays first in the FROM clause under these too, whatever they join or project.
    private static readonly FrozenSet<string> _AfterLock = _BeforeLock
        .Concat([
            nameof(Queryable.Select),
            nameof(Queryable.SelectMany),
            nameof(Queryable.Join),
            nameof(Queryable.LeftJoin),
            nameof(Queryable.GroupJoin),
            nameof(Queryable.First),
            nameof(Queryable.FirstOrDefault),
            nameof(Queryable.Single),
            nameof(Queryable.SingleOrDefault),
            nameof(Queryable.Last),
            nameof(Queryable.LastOrDefault),
            nameof(Queryable.ElementAt),
            nameof(Queryable.ElementAtOrDefault),
        ])
        .ToFrozenSet(StringComparer.Ordinal);

    public Expression QueryCompilationStarting(Expression queryExpression, QueryExpressionEventData eventData)
    {
        var finder = new LockFinder();
        finder.Visit(queryExpression);

        if (finder.Locks.Count == 0)
        {
            return queryExpression;
        }

        if (finder.Locks.Count > 1)
        {
            throw new InvalidOperationException(
                "A query can lock the rows of one table once. Remove the extra row lock."
            );
        }

        var (lockCall, strength) = finder.Locks[0];
        var name = lockCall.Method.Name;

        if (!strengths.Contains(strength))
        {
            throw new InvalidOperationException($"{engine} has no row lock for {name}. Use ForUpdate.");
        }

        _EnsureGeneratorIsActive(eventData.Context, name);
        _EnsureLockIsOnTheQueriedTable(queryExpression, lockCall);
        _EnsureOneTable(_FindRoot(lockCall), name);

        return new LockReplacer(lockCall, _ToTaggedSource(lockCall, strength)).Visit(queryExpression);
    }

    /// <summary>
    /// The tag is inert when another package replaced the SQL generator after this one, so the lock would be a comment.
    /// </summary>
    private void _EnsureGeneratorIsActive(DbContext? context, string name)
    {
        var factory = context?.GetService<IQuerySqlGeneratorFactory>();

        if (factory is null || !generatorFactoryType.IsInstanceOfType(factory))
        {
            throw new InvalidOperationException(
                $"{name} cannot lock rows because the context's SQL generator is {factory?.GetType().Name ?? "missing"}, not the {engine} row-lock generator. Remove the other replacement of {nameof(IQuerySqlGeneratorFactory)}."
            );
        }
    }

    private static void _EnsureLockIsOnTheQueriedTable(Expression query, MethodCallExpression lockCall)
    {
        var name = lockCall.Method.Name;
        var current = query;

        while (!ReferenceEquals(current, lockCall))
        {
            if (!_TryGetOperator(current, out var call))
            {
                throw new InvalidOperationException(
                    $"{name} must be on the table the query starts from, not inside a subquery or on the other side of a join."
                );
            }

            _EnsureAllowed(call, _AfterLock, name, "after");
            current = call.Arguments[0];
        }
    }

    private static IEntityType _FindRoot(MethodCallExpression lockCall)
    {
        var name = lockCall.Method.Name;
        var current = lockCall.Arguments[0];

        while (_TryGetOperator(current, out var call))
        {
            _EnsureAllowed(call, _BeforeLock, name, "before");
            current = call.Arguments[0];
        }

        // Derived roots are raw SQL, table-valued functions, and temporal history: none is a table whose rows can lock.
        return current is EntityQueryRootExpression root && root.GetType() == typeof(EntityQueryRootExpression)
            ? root.EntityType
            : throw new InvalidOperationException(
                $"{name} needs a query that starts from a mapped table. Raw SQL, table-valued functions, and temporal history cannot be locked."
            );
    }

    private static void _EnsureOneTable(IEntityType entityType, string name)
    {
        var tables = entityType
            .GetDerivedTypesInclusive()
            .SelectMany(type => type.GetTableMappings())
            .Select(mapping => mapping.Table)
            .Distinct()
            .Count();

        if (tables != 1 || entityType.GetViewMappings().Any() || entityType.GetSqlQueryMappings().Any())
        {
            throw new InvalidOperationException(
                $"{name} needs an entity stored in exactly one table. '{entityType.DisplayName()}' is mapped to a view, to a query, or across several tables (TPT, TPC, or entity splitting), so the lock would miss part of the row."
            );
        }
    }

    private static void _EnsureAllowed(
        MethodCallExpression call,
        FrozenSet<string> allowed,
        string name,
        string position
    )
    {
        var declaringType = call.Method.DeclaringType;

        var isKnown =
            declaringType == typeof(Queryable)
            || declaringType == typeof(EntityFrameworkQueryableExtensions)
            || declaringType == typeof(RelationalQueryableExtensions);

        if (!isKnown || !allowed.Contains(call.Method.Name))
        {
            throw new InvalidOperationException(
                $"{call.Method.Name} is not supported {position} {name}, because the locked rows would not be the rows the query returns. Lock the rows first, then run the other query in the same transaction."
            );
        }
    }

    private static bool _TryGetOperator(Expression expression, [NotNullWhen(true)] out MethodCallExpression? call)
    {
        call = expression as MethodCallExpression;

        return call is { Object: null, Arguments.Count: > 0 };
    }

    private static MethodCallExpression _ToTaggedSource(MethodCallExpression lockCall, RowLockStrength strength)
    {
        var wait = lockCall.Arguments.Count switch
        {
            1 => RowLockWait.Wait,
            // A compiled query never runs the operator, so this is the only check its wait value gets.
            _ when lockCall.Arguments[1] is ConstantExpression { Value: RowLockWait value } => Argument.IsInEnum(value),
            _ => throw new InvalidOperationException(
                $"The wait argument of {lockCall.Method.Name} must be a constant in a compiled query."
            ),
        };

        var elementType = lockCall.Method.GetGenericArguments();

        var tagged = Expression.Call(
            typeof(EntityFrameworkQueryableExtensions),
            nameof(EntityFrameworkQueryableExtensions.TagWith),
            elementType,
            lockCall.Arguments[0],
            Expression.Constant(new RowLockRequest(strength, wait).ToTag())
        );

        // A context can split queries by default. Every extra command would lock again, so a lock pins one command.
        return Expression.Call(
            typeof(RelationalQueryableExtensions),
            nameof(RelationalQueryableExtensions.AsSingleQuery),
            elementType,
            tagged
        );
    }

    private sealed class LockFinder : ExpressionVisitor
    {
        public List<(MethodCallExpression Call, RowLockStrength Strength)> Locks { get; } = [];

        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            if (node.Method.GetCustomAttribute<RowLockOperatorAttribute>() is { } marker)
            {
                Locks.Add((node, marker.Strength));
            }

            return base.VisitMethodCall(node);
        }
    }

    private sealed class LockReplacer(MethodCallExpression lockCall, Expression replacement) : ExpressionVisitor
    {
        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            return ReferenceEquals(node, lockCall) ? replacement : base.VisitMethodCall(node);
        }
    }
}
