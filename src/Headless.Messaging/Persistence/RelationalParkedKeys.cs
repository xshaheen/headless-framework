// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Messaging.Persistence;

/// <summary>
/// The SQL that finds parked keys, shared by the operator list and the backlog read so both report the same keys.
/// </summary>
internal static class RelationalParkedKeys
{
    /// <summary>
    /// Selects <paramref name="columns"/> of the row that parks each key, one row per key, from
    /// <paramref name="source"/>, a received table with its hints. <paramref name="filter"/> is empty or starts with
    /// <c> AND </c>.
    /// </summary>
    /// <remarks>
    /// Each kind of row has its own filtered index, and a condition that joins the two kinds with <c>OR</c> could use
    /// neither, so they are read apart. An unfinished replay counts only once it lost its consumer: until then it is
    /// about to run, and nothing needs an operator.
    /// </remarks>
    public static string Holders(MessagingTables t, string source, string columns, string filter)
    {
        return $"""
            SELECT {columns} FROM {source} WHERE {t.IsInboxRecord} = {t.True} AND {t.HoldsParkedKey}{filter}
            UNION ALL
            SELECT {columns} FROM {source}
            WHERE {t.IsInboxRecord} = {t.True} AND {t.ParksKey} = {t.True} AND {t.SequenceKey} IS NOT NULL
              AND {t.SequencePosition} IS NOT NULL AND {t.IsInboxOrphaned} = {t.True}
              AND NOT ({RelationalMessageFilter.Terminal(t)}){filter}
            """;
    }

    /// <summary>
    /// Matches one received row that <see cref="Holders"/> selects. It joins both kinds of row, so it suits a select
    /// list over rows already found, never a filter that searches for them.
    /// </summary>
    public static string IsHolder(MessagingTables t)
    {
        return $"({t.IsInboxRecord} = {t.True} AND ({t.HoldsParkedKey} OR ({t.GuardsParkedKey} AND {t.IsInboxOrphaned} = {t.True} AND NOT ({RelationalMessageFilter.Terminal(t)}))))";
    }

    /// <summary>
    /// Counts the unfinished rows that wait behind the row the outer query names <paramref name="holder"/>, which must
    /// expose the identifier, version, consumer identity, and sequence key.
    /// </summary>
    public static string WaitingBehind(MessagingTables t, string source, string holder)
    {
        return $"""
            (
                SELECT COUNT(*) FROM {source}
                WHERE {t.Version} = {holder}.{t.Version} AND {t.ConsumerIdentity} = {holder}.{t.ConsumerIdentity}
                  AND {t.SequenceKey} = {holder}.{t.SequenceKey} AND {t.SequenceKey} IS NOT NULL
                  AND {t.Id} <> {holder}.{t.Id} AND NOT ({RelationalMessageFilter.Terminal(t)})
            )
            """;
    }
}
