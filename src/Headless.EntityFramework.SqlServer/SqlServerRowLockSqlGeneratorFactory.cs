// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Linq.Expressions;
using Headless.EntityFramework.Internal;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Query.SqlExpressions;
using Microsoft.EntityFrameworkCore.SqlServer.Infrastructure.Internal;
using Microsoft.EntityFrameworkCore.SqlServer.Query.Internal;
using Microsoft.EntityFrameworkCore.Storage;

namespace Headless.EntityFramework.SqlServer;

#pragma warning disable EF1001 // EF Core has no public hook that adds a table hint, so this derives from the SQL Server provider's own generator. Recheck its constructor on every provider upgrade.
internal sealed class SqlServerRowLockSqlGeneratorFactory(
    QuerySqlGeneratorDependencies dependencies,
    IRelationalTypeMappingSource typeMappingSource,
    ISqlServerSingletonOptions options
) : IQuerySqlGeneratorFactory
{
    public QuerySqlGenerator Create()
    {
        return new SqlServerRowLockSqlGenerator(dependencies, typeMappingSource, options);
    }

    private sealed class SqlServerRowLockSqlGenerator(
        QuerySqlGeneratorDependencies dependencies,
        IRelationalTypeMappingSource typeMappingSource,
        ISqlServerSingletonOptions options
    ) : SqlServerQuerySqlGenerator(dependencies, typeMappingSource, options)
    {
        private RowLockTarget? _target;

        protected override void GenerateRootCommand(Expression queryExpression)
        {
            _target = RowLockTarget.Find(queryExpression);

            base.GenerateRootCommand(queryExpression);
        }

        protected override Expression VisitTable(TableExpression tableExpression)
        {
            var result = base.VisitTable(tableExpression);

            if (_target is not null && ReferenceEquals(tableExpression, _target.Table))
            {
                _AppendLock(_target);
            }

            return result;
        }

        /// <summary>
        /// Hints the table, then joins it to its own clustered index. A nonclustered index that covers the query would
        /// otherwise take the lock on its own entry alone, and an update that reaches the row another way would pass.
        /// The first reference stays free to seek any index.
        /// </summary>
        private void _AppendLock(RowLockTarget target)
        {
            if (target.Table.Table is not ITable { PrimaryKey: { } primaryKey } table)
            {
                throw new InvalidOperationException(
                    $"A SQL Server row lock needs a primary key, and '{target.Table.Name}' has none."
                );
            }

            // Both locks last until the transaction ends without HOLDLOCK, which would add range locks that block
            // inserts of rows the query never returned.
            var isShare = target.Request.Strength is RowLockStrength.Share;

            var hints =
                (isShare ? "REPEATABLEREAD, ROWLOCK" : "UPDLOCK, ROWLOCK")
                + target.Request.Wait switch
                {
                    // READPAST fails under SERIALIZABLE, the TransactionScope default, and under SNAPSHOT, unless the
                    // table itself names a level that allows it. REPEATABLEREAD does. READCOMMITTEDLOCK does too, but not
                    // on a table that also takes UPDLOCK, as this one does.
                    RowLockWait.SkipLocked => isShare ? ", READPAST" : ", REPEATABLEREAD, READPAST",
                    RowLockWait.NoWait => ", NOWAIT",
                    _ => "",
                };

            var sqlHelper = Dependencies.SqlGenerationHelper;
            var source = sqlHelper.DelimitIdentifier(target.Table.Alias);
            var row = sqlHelper.DelimitIdentifier(target.Table.Alias + "$row");

            var sameRow = string.Join(
                " AND ",
                primaryKey
                    .Columns.Select(column => sqlHelper.DelimitIdentifier(column.Name))
                    .Select(column => $"{source}.{column} = {row}.{column}")
            );

            Sql.AppendLine($" WITH ({hints})")
                .Append($"INNER JOIN {sqlHelper.DelimitIdentifier(table.Name, table.Schema)} AS {row}")
                .Append($" WITH ({hints}, INDEX(1)) ON {sameRow}");
        }
    }
}
#pragma warning restore EF1001
