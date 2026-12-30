// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections;
using System.Data.Common;
using System.Globalization;
using System.Linq.Expressions;
using System.Reflection;
using Headless.Fencing;
using Headless.Jobs;
using Headless.Jobs.Internal;
using Headless.Sql;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>
/// Seeds, reads, and edits job rows on their own connections, so a scenario can stage and inspect state that no public
/// store operation produces. Every statement is raw SQL over the store's own table descriptors and parameter binding,
/// so a seeded row is stored exactly as the store would store it.
/// </summary>
/// <remarks>
/// A tracked read keeps the loaded rows, and <see cref="SaveChangesAsync" /> writes back only the columns a test
/// changed. Filters run in memory: a test database holds few rows.
/// </remarks>
public sealed class JobsTestDb : IAsyncDisposable, IDisposable
{
    private readonly List<object> _added = [];
    private readonly List<(object Entity, JobsTestMapping Mapping, object?[] Snapshot)> _tracked = [];

    internal JobsTestDb(JobsRelationalTables tables, Func<DbConnection> createConnection)
    {
        Tables = tables;
        CreateConnection = createConnection;
    }

    internal JobsRelationalTables Tables { get; }

    internal Func<DbConnection> CreateConnection { get; }

    /// <summary>A database over the store <paramref name="services" /> registered.</summary>
    public static JobsTestDb For(IServiceProvider services)
    {
        var storage = services.GetRequiredService<RelationalJobsStorage>();

        return new JobsTestDb(storage.Tables, storage.CreateConnection);
    }

    public JobsTestSet<TEntity> Set<TEntity>()
        where TEntity : class => new(this);

    public void Add(object entity) => _added.Add(entity);

    public void AddRange(params IEnumerable<object> entities) => _added.AddRange(entities);

    /// <summary>Inserts the added rows and writes the tracked rows' changes, in one transaction.</summary>
    public async Task<int> SaveChangesAsync(CancellationToken cancellationToken)
    {
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var session = _Session(connection, transaction);
        var written = 0;

        foreach (var entity in _InInsertOrder(_Flatten(_added)))
        {
            await _InsertAsync(session, entity, cancellationToken);
            written++;
        }

        for (var index = 0; index < _tracked.Count; index++)
        {
            var (entity, mapping, snapshot) = _tracked[index];
            var current = mapping.Values(entity);

            if (await _UpdateAsync(session, mapping, snapshot, current, cancellationToken))
            {
                _tracked[index] = (entity, mapping, current);
                written++;
            }
        }

        await transaction.CommitAsync(cancellationToken);
        _added.Clear();

        return written;
    }

    internal async Task<List<TEntity>> LoadAsync<TEntity>(bool tracked, CancellationToken cancellationToken)
        where TEntity : class
    {
        var mapping = JobsTestMapping.For(Tables, typeof(TEntity));
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await using var command = _Session(connection, transaction: null)
            .Command($"SELECT {mapping.Table.ColumnList} FROM {mapping.Table.Sql}");
        var rows = await command.ReadAsync(reader => (TEntity)mapping.Read(reader), cancellationToken);

        if (tracked)
        {
            _tracked.AddRange(rows.Select(row => ((object)row, mapping, mapping.Values(row))));
        }

        return rows;
    }

    internal async Task<int> UpdateAsync<TEntity>(
        IReadOnlyList<TEntity> rows,
        Action<TEntity> mutate,
        CancellationToken cancellationToken
    )
        where TEntity : class
    {
        var mapping = JobsTestMapping.For(Tables, typeof(TEntity));
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var session = _Session(connection, transaction);

        foreach (var row in rows)
        {
            var before = mapping.Values(row);
            mutate(row);
            await _UpdateAsync(session, mapping, before, mapping.Values(row), cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);

        return rows.Count;
    }

    internal async Task<int> DeleteAsync<TEntity>(IReadOnlyList<TEntity> rows, CancellationToken cancellationToken)
        where TEntity : class
    {
        var mapping = JobsTestMapping.For(Tables, typeof(TEntity));
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var session = _Session(connection, transaction);
        var deleted = 0;

        // Children go before parents, because the parent foreign key refuses the other order.
        foreach (var row in _InInsertOrder([.. rows]).Reverse())
        {
            var values = mapping.Values(row);
            await using var command = session.Command($"DELETE FROM {mapping.Table.Sql} WHERE {mapping.KeyPredicate}");
            mapping.BindKey(command, values);
            deleted += await command.ExecuteAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);

        return deleted;
    }

    public void Dispose()
    {
        _added.Clear();
        _tracked.Clear();
    }

    public ValueTask DisposeAsync()
    {
        Dispose();

        return ValueTask.CompletedTask;
    }

    private JobsSession _Session(DbConnection connection, DbTransaction? transaction) =>
        new(connection, transaction, Tables, commandTimeoutSeconds: 30);

    private async Task _InsertAsync(JobsSession session, object entity, CancellationToken cancellationToken)
    {
        switch (entity)
        {
            case TimeJobEntity job:
                await session.InsertTimeJobsAsync([job], cancellationToken);
                return;
            case CronJobEntity cron:
                await session.InsertCronJobsAsync([cron], cancellationToken);
                return;
            case CronJobOccurrenceEntity occurrence:
                await session.InsertCronJobOccurrencesAsync([occurrence], cancellationToken);
                return;
        }

        var mapping = JobsTestMapping.For(Tables, entity.GetType());
        var values = mapping.Values(entity);
        var names = Enumerable
            .Range(0, values.Length)
            .Select(index => "@v" + index.ToString(CultureInfo.InvariantCulture))
            .ToArray();
        await using var command = session.Command(
            $"INSERT INTO {mapping.Table.Sql} ({mapping.Table.ColumnList}) VALUES ({string.Join(", ", names)})"
        );

        for (var index = 0; index < values.Length; index++)
        {
            mapping.Bind(command, "v" + index.ToString(CultureInfo.InvariantCulture), index, values[index]);
        }

        await command.ExecuteAsync(cancellationToken);
    }

    private static async Task<bool> _UpdateAsync(
        JobsSession session,
        JobsTestMapping mapping,
        object?[] before,
        object?[] after,
        CancellationToken cancellationToken
    )
    {
        var changed = Enumerable
            .Range(0, after.Length)
            .Where(index => !StructuralComparisons.StructuralEqualityComparer.Equals(before[index], after[index]))
            .ToArray();

        if (changed.Length == 0)
        {
            return false;
        }

        await using var command = session.Command(
            $"UPDATE {mapping.Table.Sql} SET "
                + string.Join(", ", changed.Select(index => $"{mapping.Table.Columns[index]} = @v{index}"))
                + $" WHERE {mapping.KeyPredicate}"
        );

        foreach (var index in changed)
        {
            mapping.Bind(command, "v" + index.ToString(CultureInfo.InvariantCulture), index, after[index]);
        }

        mapping.BindKey(command, before);
        (await command.ExecuteAsync(cancellationToken))
            .Should()
            .Be(1, $"the edited {mapping.Table.TableName} row exists");

        return true;
    }

    // A time job's children ride along on its Children list, and are stored as rows that name it as their parent.
    private static List<object> _Flatten(IEnumerable<object> entities)
    {
        List<object> rows = [];
        HashSet<object> seen = [with(ReferenceEqualityComparer.Instance)];
        Queue<object> pending = new(entities);

        while (pending.TryDequeue(out var entity))
        {
            if (!seen.Add(entity))
            {
                continue;
            }

            rows.Add(entity);

            if (entity is TimeJobEntity job)
            {
                if (job.Id == Guid.Empty)
                {
                    job.Id = Guid.NewGuid();
                }

                foreach (var child in job.Children)
                {
                    child.ParentId = job.Id;
                    pending.Enqueue(child);
                }
            }
        }

        return rows;
    }

    // Referenced rows first: definitions, then time jobs parents before children, then everything that points at them.
    private static IEnumerable<object> _InInsertOrder(IReadOnlyList<object> entities)
    {
        var jobs = entities.OfType<TimeJobEntity>().ToDictionary(job => job.Id);

        return entities.OrderBy(entity =>
            entity switch
            {
                CronJobEntity => 0,
                TimeJobEntity job => 1 + Depth(job),
                CronJobOccurrenceEntity => 1_000,
                _ => 2_000,
            }
        );

        int Depth(TimeJobEntity job)
        {
            var depth = 0;

            while (job.ParentId is { } parent && jobs.TryGetValue(parent, out var next) && depth < 500)
            {
                job = next;
                depth++;
            }

            return depth;
        }
    }
}

/// <summary>Hands out <see cref="JobsTestDb" /> instances over one host's store.</summary>
public sealed class JobsTestDbFactory(IServiceProvider services)
{
    public JobsTestDb CreateDbContext() => JobsTestDb.For(services);

    public Task<JobsTestDb> CreateDbContextAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        return Task.FromResult(CreateDbContext());
    }
}

/// <summary>One table's rows, filtered in memory.</summary>
public sealed class JobsTestSet<TEntity>
    where TEntity : class
{
    private readonly JobsTestDb _db;
    private readonly Func<TEntity, bool>[] _filters;
    private readonly bool _tracked;

    internal JobsTestSet(JobsTestDb db, Func<TEntity, bool>[]? filters = null, bool tracked = true)
    {
        _db = db;
        _filters = filters ?? [];
        _tracked = tracked;
    }

    public JobsTestSet<TEntity> AsNoTracking() => new(_db, _filters, tracked: false);

    public JobsTestSet<TEntity> Where(Func<TEntity, bool> predicate) => new(_db, [.. _filters, predicate], _tracked);

    public JobsTestQuery<TResult> Select<TResult>(Func<TEntity, TResult> selector) =>
        new(async ct => [.. (await ToListAsync(ct)).Select(selector)]);

    public JobsTestQuery<TEntity> OrderBy<TKey>(Func<TEntity, TKey> key) =>
        new(async ct => [.. (await ToListAsync(ct)).OrderBy(key)]);

    public void Add(TEntity entity) => _db.Add(entity);

    public void AddRange(params IEnumerable<TEntity> entities)
    {
        foreach (var entity in entities)
        {
            _db.Add(entity);
        }
    }

    public Task AddRangeAsync(IEnumerable<TEntity> entities, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        AddRange(entities);

        return Task.CompletedTask;
    }

    public async Task<List<TEntity>> ToListAsync(CancellationToken cancellationToken)
    {
        var rows = await _db.LoadAsync<TEntity>(_tracked, cancellationToken);

        return [.. rows.Where(row => _filters.All(filter => filter(row)))];
    }

    public async Task<TEntity[]> ToArrayAsync(CancellationToken cancellationToken) =>
        [.. await ToListAsync(cancellationToken)];

    public async Task<TEntity> SingleAsync(CancellationToken cancellationToken) =>
        (await ToListAsync(cancellationToken)).Single();

    public Task<TEntity> SingleAsync(Func<TEntity, bool> predicate, CancellationToken cancellationToken) =>
        Where(predicate).SingleAsync(cancellationToken);

    public async Task<TEntity?> SingleOrDefaultAsync(CancellationToken cancellationToken) =>
        (await ToListAsync(cancellationToken)).SingleOrDefault();

    public Task<TEntity?> SingleOrDefaultAsync(Func<TEntity, bool> predicate, CancellationToken cancellationToken) =>
        Where(predicate).SingleOrDefaultAsync(cancellationToken);

    public async Task<TEntity> FirstAsync(CancellationToken cancellationToken) =>
        (await ToListAsync(cancellationToken))[0];

    public Task<TEntity> FirstAsync(Func<TEntity, bool> predicate, CancellationToken cancellationToken) =>
        Where(predicate).FirstAsync(cancellationToken);

    public async Task<int> CountAsync(CancellationToken cancellationToken) =>
        (await ToListAsync(cancellationToken)).Count;

    public Task<int> CountAsync(Func<TEntity, bool> predicate, CancellationToken cancellationToken) =>
        Where(predicate).CountAsync(cancellationToken);

    public async Task<bool> AnyAsync(CancellationToken cancellationToken) =>
        (await ToListAsync(cancellationToken)).Count > 0;

    public Task<bool> AnyAsync(Func<TEntity, bool> predicate, CancellationToken cancellationToken) =>
        Where(predicate).AnyAsync(cancellationToken);

    public async Task<Dictionary<TKey, TEntity>> ToDictionaryAsync<TKey>(
        Func<TEntity, TKey> key,
        CancellationToken cancellationToken
    )
        where TKey : notnull => (await ToListAsync(cancellationToken)).ToDictionary(key);

    public async Task<int> ExecuteUpdateAsync(
        Action<JobsTestSetters<TEntity>> setters,
        CancellationToken cancellationToken
    )
    {
        var changes = new JobsTestSetters<TEntity>();
        setters(changes);
        var rows = await AsNoTracking().ToListAsync(cancellationToken);

        return await _db.UpdateAsync(rows, changes.Apply, cancellationToken);
    }

    public async Task<int> ExecuteDeleteAsync(CancellationToken cancellationToken)
    {
        var rows = await AsNoTracking().ToListAsync(cancellationToken);

        return await _db.DeleteAsync(rows, cancellationToken);
    }
}

/// <summary>A projected or ordered read.</summary>
public sealed class JobsTestQuery<T>(Func<CancellationToken, Task<List<T>>> load)
{
    public JobsTestQuery<T> Where(Func<T, bool> predicate) => new(async ct => [.. (await load(ct)).Where(predicate)]);

    public JobsTestQuery<TResult> Select<TResult>(Func<T, TResult> selector) =>
        new(async ct => [.. (await load(ct)).Select(selector)]);

    public JobsTestQuery<T> OrderBy<TKey>(Func<T, TKey> key) => new(async ct => [.. (await load(ct)).OrderBy(key)]);

    public Task<List<T>> ToListAsync(CancellationToken cancellationToken) => load(cancellationToken);

    public async Task<T[]> ToArrayAsync(CancellationToken cancellationToken) => [.. await load(cancellationToken)];

    public async Task<T> SingleAsync(CancellationToken cancellationToken) => (await load(cancellationToken)).Single();

    public async Task<T?> SingleOrDefaultAsync(CancellationToken cancellationToken) =>
        (await load(cancellationToken)).SingleOrDefault();

    public async Task<T> FirstAsync(CancellationToken cancellationToken) => (await load(cancellationToken))[0];

    public async Task<int> CountAsync(CancellationToken cancellationToken) => (await load(cancellationToken)).Count;
}

/// <summary>The column assignments of one set-based edit.</summary>
public sealed class JobsTestSetters<TEntity>
    where TEntity : class
{
    private readonly List<Action<TEntity>> _assignments = [];

    public JobsTestSetters<TEntity> SetProperty<TValue>(Expression<Func<TEntity, TValue>> property, TValue value) =>
        SetProperty(property, _ => value);

    public JobsTestSetters<TEntity> SetProperty<TValue>(
        Expression<Func<TEntity, TValue>> property,
        Func<TEntity, TValue> value
    )
    {
        var write = _Writer(property);
        _assignments.Add(row => write(row, value(row)));

        return this;
    }

    internal void Apply(TEntity row)
    {
        foreach (var assignment in _assignments)
        {
            assignment(row);
        }
    }

    // A member of a member, such as the lease's expiry, is written through a copy, because the holder is a value type.
    private static Action<TEntity, object?> _Writer<TValue>(Expression<Func<TEntity, TValue>> property) =>
        property.Body switch
        {
            MemberExpression { Member: PropertyInfo member, Expression: ParameterExpression } => member.SetValue,
            MemberExpression
            {
                Member: PropertyInfo member,
                Expression: MemberExpression { Member: PropertyInfo holder, Expression: ParameterExpression },
            } => (row, value) =>
            {
                var copy = holder.GetValue(row);
                member.SetValue(copy, value);
                holder.SetValue(row, copy);
            },
            _ => throw new NotSupportedException($"'{property}' does not name a property of the row."),
        };
}

/// <summary>Maps a table's columns to the entity properties that hold them.</summary>
internal sealed class JobsTestMapping
{
    private const string _Lease = "Lease";

    private readonly PropertyInfo[] _properties;
    private readonly PropertyInfo?[] _leaseProperties;
    private readonly int[] _key;
    private readonly Func<DbDataReader, object> _read;

    private JobsTestMapping(
        JobsTable table,
        Type entity,
        Func<DbDataReader, object> read,
        params string[] keyProperties
    )
    {
        Table = table;
        _read = read;
        _properties = new PropertyInfo[table.Columns.Count];
        _leaseProperties = new PropertyInfo?[table.Columns.Count];

        // A table descriptor names each column property after the entity property that the column stores.
        var names = table
            .GetType()
            .GetProperties()
            .Where(property => property.PropertyType == typeof(string))
            .Select(property => (property.Name, Column: (string?)property.GetValue(table)))
            .ToArray();

        for (var index = 0; index < table.Columns.Count; index++)
        {
            var column = table.Columns[index];
            var name = names.First(x => string.Equals(x.Column, column, StringComparison.Ordinal)).Name;
            var direct = entity.GetProperty(name);

            if (direct is null && name.StartsWith(_Lease, StringComparison.Ordinal))
            {
                _properties[index] = entity.GetProperty(_Lease)!;
                _leaseProperties[index] = typeof(RowLeaseSnapshot).GetProperty(name[_Lease.Length..])!;
                continue;
            }

            _properties[index] = direct
                ?? throw new InvalidOperationException($"{entity.Name} has no property '{name}'.");
        }

        _key =
        [
            .. keyProperties.Select(key =>
                Array.FindIndex(_properties, p => string.Equals(p.Name, key, StringComparison.Ordinal))
            ),
        ];
    }

    public JobsTable Table { get; }

    public string KeyPredicate => string.Join(" AND ", _key.Select(index => $"{Table.Columns[index]} = @k{index}"));

    public static JobsTestMapping For(JobsRelationalTables tables, Type entity)
    {
        return entity switch
        {
            _ when entity == typeof(TimeJobEntity) => new(tables.TimeJobs, entity, JobsRows.TimeJob, "Id"),
            _ when entity == typeof(CronJobEntity) => new(tables.CronJobs, entity, JobsRows.CronJob, "Id"),
            _ when entity == typeof(CronJobOccurrenceEntity) => new(
                tables.CronJobOccurrences,
                entity,
                JobsRows.CronJobOccurrence,
                "Id"
            ),
            _ when entity == typeof(TimeJobAttemptEntity) => new(
                tables.TimeJobAttempts,
                entity,
                JobsRows.Attempt<TimeJobAttemptEntity>,
                "RunId",
                "Number"
            ),
            _ when entity == typeof(CronJobOccurrenceAttemptEntity) => new(
                tables.CronJobOccurrenceAttempts,
                entity,
                JobsRows.Attempt<CronJobOccurrenceAttemptEntity>,
                "RunId",
                "Number"
            ),
            _ when entity == typeof(JobIdempotencyReservationEntity) => new(
                tables.IdempotencyReservations,
                entity,
                JobsRows.IdempotencyReservation,
                "ScopeKey",
                "Function",
                "ContractVersion",
                "IdempotencyKey"
            ),
            _ when entity == typeof(JobWorkflowInstanceEntity) => new(
                tables.WorkflowInstances,
                entity,
                JobsRows.WorkflowInstance,
                "Id"
            ),
            _ when entity == typeof(JobValueEntity) => new(
                tables.JobValues,
                entity,
                JobsRows.JobValue,
                "OwnerKind",
                "OwnerId",
                "ValueKind",
                "Name"
            ),
            _ when entity == typeof(JobSignalKeyEntity) => new(tables.SignalKeys, entity, JobsRows.SignalKey, "Id"),
            _ when entity == typeof(JobCompensationDescriptorEntity) => new(
                tables.CompensationDescriptors,
                entity,
                JobsRows.CompensationDescriptor,
                "Id"
            ),
            _ when entity == typeof(JobWorkflowEventEntity) => new(
                tables.WorkflowEvents,
                entity,
                JobsRows.WorkflowEvent,
                "WorkflowId",
                "Revision"
            ),
            _ => throw new NotSupportedException($"No job table stores {entity.Name}."),
        };
    }

    public object Read(DbDataReader reader) => _read(reader);

    public object?[] Values(object entity)
    {
        var values = new object?[_properties.Length];

        for (var index = 0; index < values.Length; index++)
        {
            var value = _properties[index].GetValue(entity);
            values[index] = _leaseProperties[index] is { } lease ? lease.GetValue(value) : value;
        }

        return values;
    }

    public void BindKey(JobsCommand command, object?[] values)
    {
        foreach (var index in _key)
        {
            Bind(command, "k" + index.ToString(CultureInfo.InvariantCulture), index, values[index]);
        }
    }

    public void Bind(JobsCommand command, string name, int index, object? value)
    {
        var property = _leaseProperties[index] ?? _properties[index];
        var type = Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType;

        if (type.IsEnum)
        {
            // The lease state is stored as its number, and every other enum as its member name.
            _ =
                type == typeof(RowLeaseState)
                    ? command.Set(name, SqlColumnType.Int16, value is null ? null : Convert.ToInt16(value, null))
                    : command.Text(name, value?.ToString());
        }
        else if (type == typeof(Guid))
        {
            command.Guid(name, (Guid?)value);
        }
        else if (type == typeof(string))
        {
            command.Text(name, (string?)value);
        }
        else if (type == typeof(DateTimeOffset))
        {
            command.Instant(name, (DateTimeOffset?)value);
        }
        else if (type == typeof(bool))
        {
            command.Bool(name, (bool?)value);
        }
        else if (type == typeof(int))
        {
            command.Int32(name, (int?)value);
        }
        else if (type == typeof(long))
        {
            command.Int64(name, (long?)value);
        }
        else if (type == typeof(double))
        {
            command.Double(name, (double?)value);
        }
        else if (type == typeof(byte[]))
        {
            command.Binary(name, (byte[]?)value);
        }
        else if (type == typeof(TimeSpan[]))
        {
            command.Delays(name, (TimeSpan[]?)value);
        }
        else if (type == typeof(string[]))
        {
            command.Strings(name, (string[]?)value);
        }
        else
        {
            throw new NotSupportedException($"No parameter binding for {type.Name}.");
        }
    }
}
