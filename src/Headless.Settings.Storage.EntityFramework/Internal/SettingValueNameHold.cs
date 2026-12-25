// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage;

namespace Headless.Settings.Internal;

/// <summary>
/// Keeps every other transaction from storing a value under names that have none, until the current transaction ends: it
/// inserts one row per name and deletes them again, which takes the names' unique-index entries on every engine.
/// </summary>
/// <remarks>
/// Another transaction that already stored one of the names fails the insert with a unique violation, even when the
/// current transaction's snapshot hides that row. The rows are written with SQL built from the model, not through
/// <see cref="DbContext.SaveChangesAsync(CancellationToken)"/>, so interceptors and a save pipeline never audit or
/// announce them.
/// </remarks>
internal static class SettingValueNameHold
{
    // Below SQL Server's 2,100-parameter ceiling at eight columns a row.
    private const int _MaxRowsPerInsert = 100;

    public static async Task TakeAsync(
        DbContext db,
        IEnumerable<string> names,
        string providerName,
        string? providerKey,
        CancellationToken cancellationToken
    )
    {
        // One order for every save, so two saves of one absent group wait for each other instead of deadlocking.
        foreach (var chunk in names.Order(StringComparer.Ordinal).Chunk(_MaxRowsPerInsert))
        {
            var rows = Array.ConvertAll(chunk, name =>
                SettingValueRecord.FromStorage(
                    Guid.NewGuid(),
                    name,
                    value: "-",
                    providerName,
                    providerKey,
                    DateTimeOffset.UnixEpoch,
                    updatedAt: null
                )
            );
            var ids = Array.ConvertAll(rows, row => row.Id);

            await _InsertAsync(db, rows, cancellationToken).ConfigureAwait(false);
            await db.Set<SettingValueRecord>()
                .Where(x => ids.Contains(x.Id))
                .ExecuteDeleteAsync(cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private static async Task _InsertAsync(DbContext db, SettingValueRecord[] rows, CancellationToken cancellationToken)
    {
        var mapping = db.Model.FindEntityType(typeof(SettingValueRecord))!.GetTableMappings().Single();
        var sqlHelper = db.GetService<ISqlGenerationHelper>();
        // A shadow property has no value on the record, so the database fills its column.
        var columns = mapping.ColumnMappings.Where(column => !column.Property.IsShadowProperty()).ToArray();
        var parameters = new List<DbParameter>(columns.Length * rows.Length);

        // Only creates the parameters; EF Core builds and runs its own command for the insert.
        await using var factory = db.Database.GetDbConnection().CreateCommand();

        string bind(IColumnMapping column, SettingValueRecord row)
        {
            var name = sqlHelper.GenerateParameterName($"p{parameters.Count.ToString(CultureInfo.InvariantCulture)}");
            var value = column.Property.GetGetter().GetClrValue(row);
            parameters.Add(column.TypeMapping.CreateParameter(factory, name, value, column.Property.IsNullable));

            return name;
        }

        var sql = new StringBuilder("INSERT INTO ")
            .Append(sqlHelper.DelimitIdentifier(mapping.Table.Name, mapping.Table.Schema))
            .Append(" (")
            .AppendJoin(", ", columns.Select(column => sqlHelper.DelimitIdentifier(column.Column.Name)))
            .Append(") VALUES ")
            .AppendJoin(", ", rows.Select(row => $"({string.Join(", ", columns.Select(c => bind(c, row)))})"))
            .Append(';')
            .ToString();

        await db.Database.ExecuteSqlRawAsync(sql, parameters, cancellationToken).ConfigureAwait(false);
    }
}
