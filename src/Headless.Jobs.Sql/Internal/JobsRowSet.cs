// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using System.Globalization;
using Headless.Fencing;
using Headless.Sql;

namespace Headless.Jobs.Internal;

/// <summary>
/// The assignments and parameters of one write to a job table. Rendering it always advances the table's change marker,
/// so no write can forget it.
/// </summary>
internal sealed class JobsRowSet(ISqlDialect dialect, string changedAtColumn)
{
    // Not "Lease…": FencedRows reserves that prefix, and "now"/"applied", for its own parameters.
    private const string _Prefix = "JobsSet";

    private readonly List<string> _assignments = [];
    private readonly List<string> _assigned = [];
    private readonly List<Action<JobsCommand>> _bindings = [];
    private int _parameterCount;

    public static JobsRowSet For(JobsRelationalTables tables, IJobsLeasedTable table)
    {
        return new JobsRowSet(tables.Dialect, table.ChangedAt);
    }

    public bool IsEmpty => _assignments.Count == 0;

    /// <summary>Reserves a parameter and returns its placeholder.</summary>
    /// <param name="bind">Binds the value under the reserved name.</param>
    public string Parameter(Action<JobsCommand, string> bind)
    {
        var name = _NextName();
        _bindings.Add(command => bind(command, name));

        return "@" + name;
    }

    public string InIds(string column, IReadOnlyCollection<Guid> ids)
    {
        var name = _NextName();
        _bindings.Add(command => command.Ids(name, ids));

        return dialect.InList(column, name, SqlColumnType.Guid);
    }

    /// <summary>Reserves a parameter for one id and returns the equality that uses it.</summary>
    public string IsId(string column, Guid id)
    {
        var name = _NextName();
        _bindings.Add(command => command.Guid(name, id));

        return $"{column} = @{name}";
    }

    public JobsRowSet Expression(string column, string sql)
    {
        _assigned.Add(column);
        _assignments.Add($"{column} = {sql}");

        return this;
    }

    public JobsRowSet Value(string column, Action<JobsCommand, string> bind)
    {
        return Expression(column, Parameter(bind));
    }

    public JobsRowSet Null(string column)
    {
        return Expression(column, "NULL");
    }

    /// <summary>
    /// Ends the row's lease as <paramref name="endState" /> when one is active, and leaves any other lease as it is.
    /// Only an abandoned lease counts a takeover; every other ending starts the count over.
    /// </summary>
    public JobsRowSet EndLease(IJobsLeasedTable table, RowLeaseState endState)
    {
        var active = ((short)RowLeaseState.Active).ToString(CultureInfo.InvariantCulture);
        var ended = ((short)endState).ToString(CultureInfo.InvariantCulture);
        var takeovers = endState == RowLeaseState.Abandoned ? $"{table.LeaseTakeoverCount} + 1" : "0";

        // Both assignments read the row as it was, so they judge the same lease.
        Expression(
            table.LeaseState,
            $"CASE WHEN {table.LeaseState} = {active} THEN {ended} ELSE {table.LeaseState} END"
        );

        return Expression(
            table.LeaseTakeoverCount,
            $"CASE WHEN {table.LeaseState} = {active} THEN {takeovers} ELSE {table.LeaseTakeoverCount} END"
        );
    }

    /// <summary>Stamps <paramref name="column" /> from the database clock.</summary>
    public JobsRowSet Now(string column)
    {
        return Expression(column, SqlDialectTokens.Now);
    }

    public JobsRowSet NowPlus(string column, TimeSpan offset)
    {
        return Expression(column, NowPlusSql(offset));
    }

    /// <summary>The database clock plus <paramref name="offset" />.</summary>
    public string NowPlusSql(TimeSpan offset)
    {
        var name = _NextName();
        _bindings.Add(command => command.Duration(name, offset));

        return dialect.ShiftByDuration(SqlDialectTokens.Now, name);
    }

    /// <summary>The <c>SET</c> list, change marker included.</summary>
    public string Assignments()
    {
        IEnumerable<string> assignments = _assignments;

        // Added on each render rather than stored, so a set rendered twice stamps the marker once.
        if (!_assigned.Contains(changedAtColumn, StringComparer.Ordinal))
        {
            assignments = assignments.Append($"{changedAtColumn} = {dialect.NextChangeMarker(changedAtColumn)}");
        }

        return string.Join(", ", assignments);
    }

    /// <summary>Binds every reserved parameter on <paramref name="command" />.</summary>
    public void Bind(JobsCommand command)
    {
        foreach (var binding in _bindings)
        {
            binding(command);
        }
    }

    public FencedRowWrite ToWrite(string? condition = null)
    {
        var bindings = _bindings.ToArray();

        return new FencedRowWrite(
            Set: Assignments(),
            Condition: condition,
            Bind: bindings.Length == 0 ? null : command => _BindAll(command, bindings)
        );
    }

    private void _BindAll(DbCommand command, Action<JobsCommand>[] bindings)
    {
        // The caller owns the command; this wrapper only types its parameters.
#pragma warning disable CA2000 // Disposing the wrapper would dispose the command its caller owns and runs.
        var jobs = new JobsCommand(command, dialect);
#pragma warning restore CA2000

        foreach (var binding in bindings)
        {
            binding(jobs);
        }
    }

    private string _NextName() => _Prefix + _parameterCount++.ToString(CultureInfo.InvariantCulture);
}
