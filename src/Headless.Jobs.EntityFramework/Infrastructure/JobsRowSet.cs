// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using Headless.Fencing;
using Headless.Sql;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Headless.Jobs.Infrastructure;

/// <summary>
/// Renders the column assignments a lease transition writes alongside the lease, from the entity's EF Core model.
/// </summary>
/// <remarks>
/// Column names come from the model, so a renamed column or a non-default naming convention is honored, and each
/// value is bound through the property's own type mapping, so its value converter (enum-as-text, UTC instants, the
/// text form SQLite stores instants in) applies exactly as it does for an EF Core write.
/// </remarks>
internal sealed class JobsRowSet
{
    // Not "Lease…": FencedRows reserves that prefix, and "now"/"applied", for its own parameters.
    private const string _ParameterPrefix = "JobsSet";

    private readonly JobsEntityTable _table;
    private readonly ISqlDialect _dialect;
    private readonly string? _provider;
    private readonly List<string> _assignments = [];
    private readonly List<(RelationalTypeMapping Mapping, string Name, object? Value)> _parameters = [];
    private readonly List<(string Name, IReadOnlyCollection<Guid> Values)> _lists = [];

    private JobsRowSet(DbContext context, JobsEntityTable table)
    {
        _table = table;
        _dialect = JobsSqlDialects.Resolve(context);
        _provider = context.Database.ProviderName;
    }

    /// <summary>Starts an empty set of assignments for rows of <typeparamref name="TEntity"/>.</summary>
    public static JobsRowSet For<TEntity>(DbContext context)
        where TEntity : class
    {
        return new JobsRowSet(context, JobsEntityTable.For<TEntity>(context));
    }

    /// <summary>Whether no assignment was added.</summary>
    public bool IsEmpty => _assignments.Count == 0;

    /// <summary>The delimited column of <paramref name="propertyName"/>.</summary>
    public string Column(string propertyName) => _table.Column(propertyName);

    /// <summary>The delimited primary-key index, or <see langword="null"/> when the key has no name in the store.</summary>
    public string? KeyIndex => _table.KeyIndex;

    /// <summary>The delimited single-column index on <paramref name="propertyName"/>, or <see langword="null"/>.</summary>
    public string? Index(string propertyName) => _table.Index(propertyName);

    /// <summary>Binds <paramref name="value"/> as a parameter typed like <paramref name="propertyName"/>, and returns its placeholder.</summary>
    public string Parameter(string propertyName, object? value)
    {
        var name = _ParameterPrefix + _parameters.Count.ToString(CultureInfo.InvariantCulture);
        _parameters.Add((_table.Property(propertyName).Mapping, name, value));

        return "@" + name;
    }

    /// <summary>
    /// Binds <paramref name="value"/> as a parameter typed like <paramref name="propertyName"/> on
    /// <typeparamref name="TOtherEntity"/>, and returns its placeholder.
    /// </summary>
    public string Parameter<TOtherEntity>(DbContext context, string propertyName, object? value)
        where TOtherEntity : class
    {
        var name = _ParameterPrefix + _parameters.Count.ToString(CultureInfo.InvariantCulture);
        _parameters.Add((JobsEntityTable.For<TOtherEntity>(context).Property(propertyName).Mapping, name, value));

        return "@" + name;
    }

    /// <summary>
    /// A predicate that <paramref name="propertyName"/> equals one of <paramref name="ids"/>, bound as a single list
    /// parameter.
    /// </summary>
    /// <remarks>
    /// One parameter per id would put a large batch over SQL Server's limit of 2100 parameters per request; a list
    /// parameter keeps the count fixed whatever the batch size, as EF Core's own <c>Contains</c> translation does.
    /// </remarks>
    public string InIds(string propertyName, IReadOnlyCollection<Guid> ids)
    {
        var name = _ParameterPrefix + "List" + _lists.Count.ToString(CultureInfo.InvariantCulture);
        _lists.Add((name, ids));

        return _dialect.InList(Column(propertyName), name, SqlColumnType.Guid);
    }

    /// <summary>Binds <paramref name="value"/> as a parameter typed like the lease's <paramref name="propertyName"/>, and returns its placeholder.</summary>
    public string LeaseParameter(string propertyName, object? value)
    {
        var name = _ParameterPrefix + _parameters.Count.ToString(CultureInfo.InvariantCulture);
        _parameters.Add((_table.LeaseProperty(propertyName).Mapping, name, value));

        return "@" + name;
    }

    /// <summary>Assigns <paramref name="value"/> to <paramref name="propertyName"/>.</summary>
    public JobsRowSet Value(string propertyName, object? value)
    {
        return Expression(propertyName, Parameter(propertyName, value));
    }

    /// <summary>Assigns the database clock's current instant to a <see cref="DateTimeOffset"/> property.</summary>
    /// <remarks>
    /// The clock is read per statement, so a write that runs inside a transaction still stamps its own instant, and
    /// the instant is taken on the database, so a skewed node clock cannot move it.
    /// </remarks>
    public JobsRowSet DatabaseNow(string propertyName)
    {
        return Expression(propertyName, DatabaseNowSql(propertyName));
    }

    /// <summary>Assigns the database clock's current instant plus <paramref name="offset"/> to a <see cref="DateTimeOffset"/> property.</summary>
    /// <remarks>The due time is taken on the database, so a skewed node clock cannot move it.</remarks>
    public JobsRowSet DatabaseNowPlus(string propertyName, TimeSpan offset)
    {
        return Expression(propertyName, DatabaseNowSql(propertyName, offset));
    }

    /// <summary>The database clock's current instant, plus <paramref name="offset"/>, in the store type of <paramref name="propertyName"/>.</summary>
    public string DatabaseNowSql(string propertyName, TimeSpan offset = default)
    {
        var (_, mapping, columnType) = _table.Property(propertyName);
        var clrType = Nullable.GetUnderlyingType(mapping.ClrType) ?? mapping.ClrType;
        var isDateTimeOffset = clrType == typeof(DateTimeOffset);
        // Whole milliseconds, rendered invariant: the offset is a computed number, never caller text.
        var milliseconds = (long)Math.Round(offset.TotalMilliseconds, MidpointRounding.ToEven);
        var ms = milliseconds.ToString(CultureInfo.InvariantCulture);

        if (_provider is JobsSqlDialects.Sqlite)
        {
            // On SQLite an unconverted DateTimeOffset is text with an explicit +00:00 offset, a column mapped with
            // JobsSqliteInstantConverter is trimmed text without one, and the workflow timestamps are UTC ticks (INTEGER).
            var modifier =
                milliseconds == 0
                    ? string.Empty
                    : ", '"
                        + (milliseconds / 1000m).ToString("+0.###;-0.###", CultureInfo.InvariantCulture)
                        + " seconds'";

            var providerClrType = mapping.Converter is { } converter
                ? Nullable.GetUnderlyingType(converter.ProviderClrType) ?? converter.ProviderClrType
                : null;

            if (isDateTimeOffset && providerClrType == typeof(long))
            {
                return $"((CAST((julianday('now'{modifier}) - 2440587.5) * 86400000 AS INTEGER) * 10000) + 621355968000000000)";
            }

            return isDateTimeOffset && providerClrType != typeof(DateTime)
                ? $"(strftime('%Y-%m-%d %H:%M:%f', 'now'{modifier}) || '000+00:00')"
                : $"rtrim(rtrim(strftime('%Y-%m-%d %H:%M:%f', 'now'{modifier}), '0'), '.')";
        }

        if (_provider is JobsSqlDialects.PostgreSql)
        {
            var now = columnType.StartsWith("timestamp without time zone", StringComparison.OrdinalIgnoreCase)
                ? "(clock_timestamp() AT TIME ZONE 'UTC')"
                : "clock_timestamp()";

            return milliseconds == 0 ? now : $"({now} + {ms} * interval '1 millisecond')";
        }

        // DATEADD takes a 32-bit int, so large offsets split into whole days, remaining seconds, and milliseconds.
        var sqlServerNow = "SYSUTCDATETIME()";
        if (milliseconds != 0)
        {
            const long millisecondsPerDay = 86_400_000L;
            var days = milliseconds / millisecondsPerDay;
            var subDayMilliseconds = milliseconds % millisecondsPerDay;
            var seconds = subDayMilliseconds / 1000;
            var remainingMilliseconds = subDayMilliseconds % 1000;

            if (days != 0)
            {
                sqlServerNow = $"DATEADD(day, {days.ToString(CultureInfo.InvariantCulture)}, {sqlServerNow})";
            }

            if (seconds != 0)
            {
                sqlServerNow = $"DATEADD(second, {seconds.ToString(CultureInfo.InvariantCulture)}, {sqlServerNow})";
            }

            if (remainingMilliseconds != 0)
            {
                sqlServerNow =
                    $"DATEADD(millisecond, {remainingMilliseconds.ToString(CultureInfo.InvariantCulture)}, {sqlServerNow})";
            }
        }

        return isDateTimeOffset ? $"TODATETIMEOFFSET({sqlServerNow}, 0)" : sqlServerNow;
    }

    /// <summary>Assigns trusted SQL <paramref name="sql"/> to <paramref name="propertyName"/>.</summary>
    public JobsRowSet Expression(string propertyName, string sql)
    {
        _assignments.Add($"{Column(propertyName)} = {sql}");

        return this;
    }

    /// <summary>The assignments as the write a transition composes into its statement.</summary>
    /// <param name="condition">An extra predicate over the row, for <c>WriteAsync</c> only.</param>
    /// <remarks>
    /// Every write also stamps the row's change marker, unless the caller assigned it, so a change read on any node
    /// sees each fenced transition (claim, settle, release, revoke) exactly as it sees an EF Core update.
    /// </remarks>
    public FencedRowWrite ToWrite(string? condition = null)
    {
        var parameters = _parameters.ToArray();
        var lists = _lists.ToArray();
        var dialect = _dialect;
        // Computed per render rather than added to the assignments, so a set rendered twice stamps the marker once.
        var assignments = _ChangeMarkerAssignment() is { } marker ? [.. _assignments, marker] : _assignments;

        return new FencedRowWrite(
            Set: assignments.Count == 0 ? null : string.Join(", ", assignments),
            Condition: condition,
            Bind: parameters.Length == 0 && lists.Length == 0
                ? null
                : command =>
                {
                    foreach (var (mapping, name, value) in parameters)
                    {
                        command.Parameters.Add(mapping.CreateParameter(command, name, value));
                    }

                    foreach (var (name, values) in lists)
                    {
                        dialect.AddListParameter(command, name, SqlColumnType.Guid, values);
                    }
                }
        );
    }

    /// <summary>
    /// The change-marker assignment: the later of the database statement clock and the row's previous marker plus one
    /// tick of the column's precision, the same value <c>JobsChangeMarker.Next</c> translates to for an EF Core update.
    /// <see langword="null"/> when the entity has no marker or the caller already assigned it.
    /// </summary>
    private string? _ChangeMarkerAssignment()
    {
        if (!_table.Has(nameof(BaseJobEntity.ChangedAt)))
        {
            return null;
        }

        var column = Column(nameof(BaseJobEntity.ChangedAt));

        if (_assignments.Exists(assignment => assignment.StartsWith(column + " = ", StringComparison.Ordinal)))
        {
            return null;
        }

        var now = DatabaseNowSql(nameof(BaseJobEntity.ChangedAt));

        if (_provider is JobsSqlDialects.PostgreSql)
        {
            // PostgreSQL timestamps count microseconds, its smallest step.
            return $"{column} = GREATEST({now}, {column} + INTERVAL '1 microsecond')";
        }

        if (_provider is JobsSqlDialects.Sqlite)
        {
            // SQLite stores the marker as text and has no tick arithmetic on it, so the clock alone stamps it, as the
            // EF Core translation does there.
            return $"{column} = {now}";
        }

        // datetimeoffset counts 100-nanosecond ticks. A CASE rather than GREATEST, which needs SQL Server 2022.
        return $"{column} = CASE WHEN DATEADD(nanosecond, 100, {column}) > {now} "
            + $"THEN DATEADD(nanosecond, 100, {column}) ELSE {now} END";
    }
}
