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
