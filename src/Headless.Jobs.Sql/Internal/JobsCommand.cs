// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless.Sql;

namespace Headless.Jobs.Internal;

/// <summary>One command with its parameters bound the way the engine's columns store them.</summary>
internal sealed class JobsCommand(DbCommand command, ISqlDialect dialect) : IAsyncDisposable
{
    public DbCommand DbCommand { get; } = command;

    public ISqlDialect Dialect { get; } = dialect;

    public JobsCommand Set(string name, SqlColumnType type, object? value)
    {
        Dialect.AddParameter(DbCommand, name, type, value);

        return this;
    }

    public JobsCommand Guid(string name, Guid? value)
    {
        return Set(name, SqlColumnType.Guid, value);
    }

    /// <summary>Binds a string compared with a column of <paramref name="maxLength" /> characters.</summary>
    public JobsCommand Text(string name, string? value, int maxLength)
    {
        // A value longer than the column must still compare unequal instead of being cut to fit the parameter.
        return Set(name, SqlColumnType.LookupText(maxLength, value), value);
    }

    /// <summary>Binds a string with no declared bound, or one whose column rejects an overlong value itself.</summary>
    public JobsCommand Text(string name, string? value)
    {
        return Set(name, SqlColumnType.Text(-1), value);
    }

    public JobsCommand Enum<TEnum>(string name, TEnum value)
        where TEnum : struct, Enum
    {
        return Set(name, SqlColumnType.Text(JobsColumnLengths.Enum), JobsEnumText<TEnum>.Of(value));
    }

    public JobsCommand Enum<TEnum>(string name, TEnum? value)
        where TEnum : struct, Enum
    {
        return Set(
            name,
            SqlColumnType.Text(JobsColumnLengths.Enum),
            value is { } present ? JobsEnumText<TEnum>.Of(present) : null
        );
    }

    public JobsCommand Int32(string name, int? value)
    {
        return Set(name, SqlColumnType.Int32, value);
    }

    public JobsCommand Int64(string name, long? value)
    {
        return Set(name, SqlColumnType.Int64, value);
    }

    public JobsCommand Double(string name, double? value)
    {
        // The dialect kit has no floating-point type; each driver infers it from the CLR value.
        var parameter = DbCommand.CreateParameter();
        parameter.ParameterName = name;
        parameter.DbType = System.Data.DbType.Double;
        parameter.Value = value is { } present ? present : DBNull.Value;
        DbCommand.Parameters.Add(parameter);

        return this;
    }

    public JobsCommand Bool(string name, bool? value)
    {
        return Set(name, SqlColumnType.Boolean, value);
    }

    public JobsCommand Instant(string name, DateTimeOffset? value)
    {
        return Set(name, SqlColumnType.Timestamp, value);
    }

    public JobsCommand Binary(string name, byte[]? value)
    {
        return Set(name, SqlColumnType.Binary, value);
    }

    public JobsCommand Duration(string name, TimeSpan value)
    {
        Dialect.AddDuration(DbCommand, name, value);

        return this;
    }

    public JobsCommand Ids(string name, IReadOnlyCollection<Guid> values)
    {
        Dialect.AddListParameter(DbCommand, name, SqlColumnType.Guid, values);

        return this;
    }

    public JobsCommand Texts(string name, IReadOnlyCollection<string> values, int maxLength)
    {
        Dialect.AddListParameter(DbCommand, name, SqlColumnType.LookupText(maxLength, values), values);

        return this;
    }

    public JobsCommand Bind(Action<JobsCommand>? bind)
    {
        bind?.Invoke(this);

        return this;
    }

    /// <summary>Runs a write and returns the rows it changed.</summary>
    public async Task<int> ExecuteAsync(CancellationToken cancellationToken)
    {
        return await SqlCancellation
            .ObserveAsync(DbCommand.ExecuteNonQueryAsync(cancellationToken), cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<List<T>> ReadAsync<T>(Func<DbDataReader, T> read, CancellationToken cancellationToken)
    {
        await using var reader = await SqlCancellation
            .ObserveAsync(DbCommand.ExecuteReaderAsync(cancellationToken), cancellationToken)
            .ConfigureAwait(false);

        var rows = new List<T>();

        // A cancelled row fetch surfaces the driver's own error, as a cancelled execute does.
        while (
            await SqlCancellation
                .ObserveAsync(reader.ReadAsync(cancellationToken), cancellationToken)
                .ConfigureAwait(false)
        )
        {
            rows.Add(read(reader));
        }

        return rows;
    }

    public async Task<T?> ReadFirstAsync<T>(Func<DbDataReader, T> read, CancellationToken cancellationToken)
    {
        await using var reader = await SqlCancellation
            .ObserveAsync(DbCommand.ExecuteReaderAsync(cancellationToken), cancellationToken)
            .ConfigureAwait(false);

        return await SqlCancellation
            .ObserveAsync(reader.ReadAsync(cancellationToken), cancellationToken)
            .ConfigureAwait(false)
            ? read(reader)
            : default;
    }

    public async Task<bool> AnyAsync(CancellationToken cancellationToken)
    {
        await using var reader = await SqlCancellation
            .ObserveAsync(DbCommand.ExecuteReaderAsync(cancellationToken), cancellationToken)
            .ConfigureAwait(false);

        return await SqlCancellation
            .ObserveAsync(reader.ReadAsync(cancellationToken), cancellationToken)
            .ConfigureAwait(false);
    }

    public ValueTask DisposeAsync()
    {
        return DbCommand.DisposeAsync();
    }
}
