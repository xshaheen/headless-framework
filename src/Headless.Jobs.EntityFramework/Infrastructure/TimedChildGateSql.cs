// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;

namespace Headless.Jobs.Infrastructure;

/// <summary>
/// Builds the native-SQL fragment of the timed-descendant claim gate for the PostgreSQL and SQL Server
/// fallback claims, which select timed rows directly (<c>ExecutionTime IS NOT NULL</c>) and so must keep a timed
/// descendant out of the claim until its parent reached its matching terminal state. Mirrors the generic-EF
/// <c>WhereClaimableUnderParentTerminalGate</c> and the in-memory <c>_ParentGateAllowsClaim</c> — the three must
/// stay in lockstep. Enum member names come from <see langword="nameof"/> (compile-time literals, never runtime
/// values), matching the string-backed <c>RunCondition</c>/<c>JobStatus</c> column conversions, so they are inlined
/// rather than parameterized.
/// </summary>
internal static class TimedChildGateSql
{
    /// <summary>
    /// Returns a leading <c>AND (...)</c> clause for a fallback candidate <c>WHERE</c>. The candidate row's columns
    /// are unqualified, so the clause embeds in a claim whose table alias the dialect chooses. Each gated run
    /// condition reads the candidate's own parent through a correlated <c>EXISTS</c> keyed on the parent id, so a
    /// candidate costs one primary-key lookup however long the finished history grows. An uncorrelated
    /// <c>parent_id IN (SELECT id ... WHERE status IN (...))</c> lets PostgreSQL build a hashed subplan from a sequential
    /// scan of every terminal row on each claim. The subquery reads the parent through a derived table whose columns
    /// are renamed, so the unqualified parent-id column can only bind to the candidate row. The clause is
    /// self-contained SQL structure built only from provider-delimited identifiers and enum-name literals.
    /// </summary>
    /// <param name="mapping">The delimited time-job columns.</param>
    /// <param name="parentTableHint">
    /// A table hint for the parent lookup, or an empty string. SQL Server pins the lookup to the primary key, because a
    /// scan of the table waits for the rows another node's claim still holds.
    /// </param>
    public static string Build(TimeJobRelationalMapping mapping, string parentTableHint)
    {
        const string onSuccess = nameof(RunCondition.OnSuccess);
        const string onFailure = nameof(RunCondition.OnFailure);
        const string onCancelled = nameof(RunCondition.OnCancelled);
        const string onFailureOrCancelled = nameof(RunCondition.OnFailureOrCancelled);
        const string onAny = nameof(RunCondition.OnAnyCompletedStatus);
        const string onDecision = nameof(RunCondition.OnDecision);
        const string succeeded = nameof(JobStatus.Succeeded);
        const string dueDone = nameof(JobStatus.DueDone);
        const string failed = nameof(JobStatus.Failed);
        const string cancelled = nameof(JobStatus.Cancelled);

        var runCondition = mapping.RunCondition;
        var outerIdentifiers = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            _UnquoteIdentifier(mapping.ParentId),
            _UnquoteIdentifier(mapping.DecisionPath),
        };
        var idAlias = _UniqueAlias("gate_id", outerIdentifiers);
        var statusAlias = _UniqueAlias("gate_status", outerIdentifiers);
        var selectedPathAlias = _UniqueAlias("gate_selected_decision_path", outerIdentifiers);

        var onSuccessParent = parentExists($"'{succeeded}', '{dueDone}'");
        var onFailureParent = parentExists($"'{failed}'");
        var onCancelledParent = parentExists($"'{cancelled}'");
        var onFailureOrCancelledParent = parentExists($"'{failed}', '{cancelled}'");
        var onAnyParent = parentExists($"'{succeeded}', '{dueDone}', '{failed}', '{cancelled}'");
        var onDecisionParent =
            $"{mapping.DecisionPath} IS NOT NULL AND EXISTS (SELECT 1 FROM (SELECT {mapping.Id} AS {idAlias}, {mapping.Status} AS {statusAlias}, {mapping.SelectedDecisionPath} AS {selectedPathAlias} FROM {mapping.Table} {parentTableHint}) AS gate_parent WHERE gate_parent.{idAlias} = {mapping.ParentId} AND gate_parent.{statusAlias} IN ('{succeeded}', '{dueDone}') AND gate_parent.{selectedPathAlias} IS NOT NULL AND gate_parent.{selectedPathAlias} = {mapping.DecisionPath})";

        // A NULL RunCondition is ungated (matches the in-memory and EF C#-null-semantics behavior). It needs its own
        // arm because SQL three-valued logic makes `NULL NOT IN (...)` evaluate to UNKNOWN — without this the row
        // would be rejected forever, contradicting the other two providers.
        return $"""
            AND ({mapping.ParentId} IS NULL
                 OR {runCondition} IS NULL
                 OR {runCondition} NOT IN ('{onSuccess}', '{onFailure}', '{onCancelled}', '{onFailureOrCancelled}', '{onAny}', '{onDecision}')
                 OR ({runCondition} = '{onSuccess}' AND {onSuccessParent})
                 OR ({runCondition} = '{onFailure}' AND {onFailureParent})
                 OR ({runCondition} = '{onCancelled}' AND {onCancelledParent})
                 OR ({runCondition} = '{onFailureOrCancelled}' AND {onFailureOrCancelledParent})
                 OR ({runCondition} = '{onAny}' AND {onAnyParent})
                 OR ({runCondition} = '{onDecision}' AND {onDecisionParent}))
            """;

        // Derived-table aliases are chosen disjoint from the mapped outer ParentId and DecisionPath column names, so
        // the unqualified outer column references can only bind to the candidate row in every dialect without naming
        // an outer table alias.
        string parentExists(string statuses)
        {
            return $"EXISTS (SELECT 1 FROM (SELECT {mapping.Id} AS {idAlias}, {mapping.Status} AS {statusAlias} FROM {mapping.Table} {parentTableHint}) AS gate_parent WHERE gate_parent.{idAlias} = {mapping.ParentId} AND gate_parent.{statusAlias} IN ({statuses}))";
        }
    }

    internal static string UnquoteIdentifier(string delimited) => _UnquoteIdentifier(delimited);

    internal static string UniqueAlias(string baseAlias, IReadOnlySet<string> reservedIdentifiers) =>
        _UniqueAlias(baseAlias, reservedIdentifiers);

    private static string _UnquoteIdentifier(string delimited)
    {
        if (delimited.Length >= 2)
        {
            var first = delimited[0];
            var last = delimited[^1];
            if ((first == '"' && last == '"') || (first == '[' && last == ']') || (first == '`' && last == '`'))
            {
                return delimited[1..^1];
            }
        }

        return delimited;
    }

    private static string _UniqueAlias(string baseAlias, IReadOnlySet<string> reservedIdentifiers)
    {
        var candidate = baseAlias;
        var suffix = 1;
        while (reservedIdentifiers.Contains(candidate))
        {
            candidate = $"{baseAlias}_{suffix.ToString(CultureInfo.InvariantCulture)}";
            suffix++;
        }

        return candidate;
    }
}
