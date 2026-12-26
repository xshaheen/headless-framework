// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage;

#pragma warning disable MA0048 // A topic file: the table and the column record it returns.
namespace Headless.Jobs.Infrastructure;

/// <summary>
/// The delimited names and type mappings of one mapped entity's table, resolved from the EF Core model once and kept
/// for the model's lifetime.
/// </summary>
/// <remarks>
/// Every native statement names its columns through this type, and a job runs about ten such statements, so resolving a
/// name from the metadata on each one would cost more than rendering the statement. Only facts of the model belong
/// here: contexts built with different application services can share one model, so the SQL dialect is resolved per
/// context by <see cref="JobsSqlDialects"/>.
/// </remarks>
internal sealed class JobsEntityTable
{
    private static readonly ConditionalWeakTable<IModel, ConcurrentDictionary<Type, JobsEntityTable>> _Tables = [];

    private readonly IEntityType _entity;
    private readonly StoreObjectIdentifier _store;
    private readonly ISqlGenerationHelper _sql;
    private readonly ConcurrentDictionary<string, JobsEntityColumn> _columns = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string?> _indexes = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<Type, object> _mappings = new();

    private JobsEntityTable(IEntityType entity, string tableName, ISqlGenerationHelper sql)
    {
        _entity = entity;
        _store = StoreObjectIdentifier.Table(tableName, entity.GetSchema());
        _sql = sql;
        Name = sql.DelimitIdentifier(tableName, entity.GetSchema());
        KeyIndex = entity.FindPrimaryKey()?.GetName(_store) is { } key ? sql.DelimitIdentifier(key) : null;
    }

    /// <summary>The delimited table, with its schema when it has one.</summary>
    public string Name { get; }

    /// <summary>The delimited primary-key index, or <see langword="null"/> when the key has no name in the store.</summary>
    public string? KeyIndex { get; }

    /// <summary>The select list of a raw query over this table that EF Core reads as the entity.</summary>
    /// <remarks>
    /// EF Core looks for a complex property's column under the property's path in a raw query (<c>Lease_State</c>) even
    /// when the model names the column (<c>LeaseState</c>), so <c>SELECT *</c> leaves out the lease, and the missing names
    /// follow the <c>*</c>. When an app renamed a column to one of them in another case (<c>lease_state</c>), that would
    /// select the name twice, which SQL Server refuses, so the list then names each column once instead.
    /// </remarks>
    public string RawQueryColumns => field ??= _BuildRawQueryColumns();

    /// <summary>The table <typeparamref name="TEntity"/> maps to.</summary>
    /// <exception cref="InvalidOperationException">The model does not map the entity to a table.</exception>
    public static JobsEntityTable For<TEntity>(DbContext context)
        where TEntity : class
    {
        return TryFor<TEntity>(context)
            ?? throw new InvalidOperationException(
                $"{typeof(TEntity).Name} is not mapped to a relational table by the Jobs DbContext."
            );
    }

    /// <summary>
    /// The table <typeparamref name="TEntity"/> maps to, or <see langword="null"/> when the model does not map the
    /// entity to a table.
    /// </summary>
    public static JobsEntityTable? TryFor<TEntity>(DbContext context)
        where TEntity : class
    {
        var model = context.Model;
        var tables = _Tables.GetValue(model, static _ => new());

        if (tables.TryGetValue(typeof(TEntity), out var table))
        {
            return table;
        }

        if (model.FindEntityType(typeof(TEntity)) is not { } entity || entity.GetTableName() is not { } tableName)
        {
            return null;
        }

        return tables.GetOrAdd(
            typeof(TEntity),
            static (_, state) =>
                new JobsEntityTable(state.entity, state.tableName, state.context.GetService<ISqlGenerationHelper>()),
            (entity, tableName, context)
        );
    }

    /// <summary>The names one statement family reads from this table, built by <paramref name="create"/> once.</summary>
    public TMapping Map<TMapping>(Func<JobsEntityTable, TMapping> create)
        where TMapping : class
    {
        return (TMapping)
            _mappings.GetOrAdd(typeof(TMapping), static (_, state) => state.create(state.table), (table: this, create));
    }

    /// <summary>Whether the entity maps <paramref name="propertyName"/>.</summary>
    public bool Has(string propertyName) => _entity.FindProperty(propertyName) is not null;

    /// <summary>The delimited column of <paramref name="propertyName"/>.</summary>
    public string Column(string propertyName) => Property(propertyName).Name;

    /// <summary>The column of <paramref name="propertyName"/>, with the mapping its values bind through.</summary>
    public JobsEntityColumn Property(string propertyName)
    {
        return _columns.GetOrAdd(
            propertyName,
            static (name, table) => table._Resolve(table._entity.FindProperty(name), name),
            this
        );
    }

    /// <summary>The column of the lease's <paramref name="propertyName"/>, with the mapping its values bind through.</summary>
    public JobsEntityColumn LeaseProperty(string propertyName)
    {
        return _columns.GetOrAdd(
            nameof(TimeJobEntity.Lease) + "." + propertyName,
            static (path, state) =>
                state.table._Resolve(
                    state
                        .table._entity.FindComplexProperty(nameof(TimeJobEntity.Lease))
                        ?.ComplexType.FindProperty(state.propertyName),
                    path
                ),
            (table: this, propertyName)
        );
    }

    /// <summary>
    /// The delimited unnamed index on <paramref name="propertyName"/> alone, or <see langword="null"/> when the model
    /// has none, so the lookup runs unhinted rather than naming an index the database does not have.
    /// </summary>
    /// <remarks>
    /// <c>ParentId</c> also has a named index over the idle rows, which a lookup that passes the status as a parameter
    /// cannot use.
    /// </remarks>
    public string? Index(string propertyName)
    {
        return _indexes.GetOrAdd(
            propertyName,
            static (name, table) =>
                table._entity.FindProperty(name) is { } property
                && table._entity.FindIndex(property)?.GetDatabaseName(table._store) is { } index
                    ? table._sql.DelimitIdentifier(index)
                    : null,
            this
        );
    }

    /// <summary>
    /// The delimited index over exactly <paramref name="propertyNames"/>, in that order, with
    /// <paramref name="filter"/> when one is given, or <see langword="null"/> when the model has none.
    /// </summary>
    /// <remarks>Walks the model's indexes, so call it from a <see cref="Map{TMapping}"/> factory only.</remarks>
    public string? CompositeIndex(ReadOnlySpan<string> propertyNames, string? filter = null)
    {
        foreach (var index in _entity.GetIndexes())
        {
            if (
                _Covers(index, propertyNames)
                && (filter is null || string.Equals(index.GetFilter(), filter, StringComparison.Ordinal))
                && index.GetDatabaseName(_store) is { } name
            )
            {
                return _sql.DelimitIdentifier(name);
            }
        }

        return null;
    }

    private string _BuildRawQueryColumns()
    {
        var columns = _entity
            .GetDefaultMappings()
            .SelectMany(static mapping => mapping.Table.Columns)
            .Distinct()
            .Select(column =>
            {
                var stored = column.PropertyMappings is [var mapping, ..]
                    ? mapping.Property.GetColumnName(_store)
                    : null;

                return (Queried: column.Name, Stored: stored ?? column.Name);
            })
            .ToArray();

        var renamed = columns
            .Where(static x => !string.Equals(x.Queried, x.Stored, StringComparison.Ordinal))
            .ToArray();
        var storedNames = columns.Select(static x => x.Stored).ToHashSet(StringComparer.OrdinalIgnoreCase);

        return renamed.Any(x => storedNames.Contains(x.Queried))
            ? string.Join(", ", columns.Select(select))
            : string.Join(", ", renamed.Select(select).Prepend("*"));

        string select((string Queried, string Stored) column) =>
            $"{_sql.DelimitIdentifier(column.Stored)} AS {_sql.DelimitIdentifier(column.Queried)}";
    }

    private static bool _Covers(IIndex index, ReadOnlySpan<string> propertyNames)
    {
        if (index.Properties.Count != propertyNames.Length)
        {
            return false;
        }

        for (var i = 0; i < propertyNames.Length; i++)
        {
            if (!string.Equals(index.Properties[i].Name, propertyNames[i], StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    private JobsEntityColumn _Resolve(IProperty? property, string path)
    {
        if (property is null)
        {
            throw new InvalidOperationException($"{_entity.ClrType.Name}.{path} is not mapped.");
        }

        var column = property.GetColumnName(_store)
            ?? throw new InvalidOperationException($"{_entity.ClrType.Name}.{path} has no column mapping.");
        var mapping = property.GetRelationalTypeMapping();

        return new(_sql.DelimitIdentifier(column), mapping, property.GetColumnType(_store) ?? mapping.StoreType);
    }
}

/// <summary>One mapped column: its delimited name, the mapping its values bind through, and its store type.</summary>
internal sealed record JobsEntityColumn(string Name, RelationalTypeMapping Mapping, string StoreType);
