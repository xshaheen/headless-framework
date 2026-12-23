// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Linq.Expressions;
using Headless.EntityFramework.Internal;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Query.SqlExpressions;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql.EntityFrameworkCore.PostgreSQL.Infrastructure.Internal;
using Npgsql.EntityFrameworkCore.PostgreSQL.Query.Internal;

namespace Headless.EntityFramework.PostgreSql;

#pragma warning disable EF1001 // EF Core has no public hook that adds a locking clause, so this derives from Npgsql's own generator. Recheck both constructors on every provider upgrade.
internal sealed class PostgreSqlRowLockSqlGeneratorFactory(
    QuerySqlGeneratorDependencies dependencies,
    IRelationalTypeMappingSource typeMappingSource,
    INpgsqlSingletonOptions options
) : IQuerySqlGeneratorFactory
{
    public QuerySqlGenerator Create()
    {
        return new PostgreSqlRowLockSqlGenerator(
            dependencies,
            typeMappingSource,
            options.ReverseNullOrderingEnabled,
            options.PostgresVersion
        );
    }

    private sealed class PostgreSqlRowLockSqlGenerator(
        QuerySqlGeneratorDependencies dependencies,
        IRelationalTypeMappingSource typeMappingSource,
        bool reverseNullOrderingEnabled,
        Version postgresVersion
    ) : NpgsqlQuerySqlGenerator(dependencies, typeMappingSource, reverseNullOrderingEnabled, postgresVersion)
    {
        private RowLockTarget? _target;

        protected override void GenerateRootCommand(Expression queryExpression)
        {
            _target = RowLockTarget.Find(queryExpression);

            base.GenerateRootCommand(queryExpression);
        }

        // LIMIT and OFFSET end the SELECT, and the locking clause follows them inside any closing parenthesis.
        protected override void GenerateLimitOffset(SelectExpression selectExpression)
        {
            base.GenerateLimitOffset(selectExpression);

            if (_target is null || !ReferenceEquals(selectExpression, _target.Select))
            {
                return;
            }

            Sql.AppendLine()
                .Append(
                    _target.Request.Strength switch
                    {
                        RowLockStrength.Update => "FOR UPDATE",
                        RowLockStrength.NoKeyUpdate => "FOR NO KEY UPDATE",
                        RowLockStrength.Share => "FOR SHARE",
                        _ => throw new InvalidOperationException($"Unknown row lock {_target.Request.Strength}."),
                    }
                )
                // Without OF, PostgreSQL locks every joined table, and refuses the nullable side of an outer join.
                .Append(" OF ")
                .Append(Dependencies.SqlGenerationHelper.DelimitIdentifier(_target.Table.Alias))
                .Append(
                    _target.Request.Wait switch
                    {
                        RowLockWait.SkipLocked => " SKIP LOCKED",
                        RowLockWait.NoWait => " NOWAIT",
                        _ => "",
                    }
                );
        }
    }
}
#pragma warning restore EF1001
