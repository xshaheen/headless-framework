// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Messaging.Persistence;

/// <summary>The argument checks and row order every store's bulk received-row operations share.</summary>
internal static class ReceivedRowBatches
{
    /// <summary>
    /// Refuses a batch that names one storage id twice: each row gets one result, and two writes of the same row in one
    /// call would each be judged against a row the other already changed.
    /// </summary>
    /// <exception cref="ArgumentException">Two rows share a storage id.</exception>
    public static void RequireDistinct<T>(IReadOnlyList<T> rows, Func<T, Guid> storageId, string paramName)
    {
        var seen = new HashSet<Guid>();
        foreach (var row in rows)
        {
            if (!seen.Add(storageId(row)))
            {
                throw new ArgumentException(
                    $"Storage id '{storageId(row)}' appears more than once; a bulk received-row operation takes each row once.",
                    paramName
                );
            }
        }
    }

    /// <summary>
    /// Keeps one copy of each row for a bulk call: the one holding the newest lease generation, the later one on a tie.
    /// A host can hold two copies of one row, such as a claim that lapsed while its batch waited and the claim its own
    /// retry pickup took after; the store refuses a call that names a row twice, and only the newest copy can still win
    /// a fenced write.
    /// </summary>
    /// <param name="rows">The rows bound for one bulk call.</param>
    /// <param name="message">The stored row each entry carries.</param>
    /// <param name="superseded">Receives every copy left out, when given.</param>
    /// <returns><paramref name="rows"/> itself when no row repeats, else the kept copies in their first order.</returns>
    public static IReadOnlyList<T> NewestCopies<T>(
        IReadOnlyList<T> rows,
        Func<T, MediumMessage> message,
        List<T>? superseded = null
    )
    {
        Dictionary<Guid, int>? positions = null;
        List<T>? kept = null;
        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            var storageId = message(row).StorageId;
            positions ??= new Dictionary<Guid, int>(rows.Count);
            if (!positions.TryGetValue(storageId, out var at))
            {
                positions.Add(storageId, kept?.Count ?? i);
                kept?.Add(row);
                continue;
            }

            kept ??= [.. rows.Take(i)];
            if (message(row).Lease.Generation >= message(kept[at]).Lease.Generation)
            {
                superseded?.Add(kept[at]);
                kept[at] = row;
            }
            else
            {
                superseded?.Add(row);
            }
        }

        return kept ?? rows;
    }

    /// <summary>
    /// Returns the positions of <paramref name="rows"/> in storage-id order, so two bulk writes over overlapping rows
    /// lock them in the same order and cannot deadlock.
    /// </summary>
    public static int[] StorageIdOrder<T>(IReadOnlyList<T> rows, Func<T, Guid> storageId)
    {
        var order = new int[rows.Count];
        for (var i = 0; i < order.Length; i++)
        {
            order[i] = i;
        }

        Array.Sort(order, (left, right) => storageId(rows[left]).CompareTo(storageId(rows[right])));

        return order;
    }

    /// <summary>A result for a row the store refused.</summary>
    public static ReceivedRowResult Refused(Guid storageId, ReceivedRowOutcome outcome)
    {
        return new ReceivedRowResult { StorageId = storageId, Outcome = outcome };
    }
}
