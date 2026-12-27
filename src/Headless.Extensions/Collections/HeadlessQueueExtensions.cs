// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Runtime.CompilerServices;
using Headless.Checks;

namespace System.Collections.Generic;

[PublicAPI]
public static class HeadlessQueueExtensions
{
    extension<T>(Queue<T> queue)
    {
        /// <summary>Adds the elements of the specified span to the end of the <see cref="Queue{T}"/>.</summary>
        /// <param name="items">The elements to enqueue.</param>
        /// <exception cref="ArgumentNullException">Thrown when <paramref name="queue"/> is <see langword="null"/>.</exception>
        [OverloadResolutionPriority(1)]
        public void EnqueueRange(params ReadOnlySpan<T> items)
        {
            Argument.IsNotNull(queue);

            foreach (var item in items)
            {
                queue.Enqueue(item);
            }
        }

        /// <summary>Adds the elements of the specified list to the end of the <see cref="Queue{T}"/>.</summary>
        /// <param name="items">The elements to enqueue.</param>
        /// <exception cref="ArgumentNullException">
        /// Thrown when <paramref name="queue"/> or <paramref name="items"/> is <see langword="null"/>.
        /// </exception>
        public void EnqueueRange(List<T> items)
        {
            Argument.IsNotNull(queue);
            Argument.IsNotNull(items);

            queue.EnqueueRange(items.AsReadOnlySpan());
        }

        /// <summary>Adds the elements of the specified sequence to the end of the <see cref="Queue{T}"/>.</summary>
        /// <param name="items">The elements to enqueue.</param>
        /// <exception cref="ArgumentNullException">
        /// Thrown when <paramref name="queue"/> or <paramref name="items"/> is <see langword="null"/>.
        /// </exception>
        public void EnqueueRange(IEnumerable<T> items)
        {
            Argument.IsNotNull(queue);
            Argument.IsNotNull(items);

            if (items is ICollection<T> collection)
            {
                queue.EnsureCapacity(queue.Count + collection.Count);
            }

            foreach (var item in items)
            {
                queue.Enqueue(item);
            }
        }
    }

    /// <summary>Creates a <see cref="Queue{T}"/> from a sequence, enqueuing the elements in iteration order.</summary>
    /// <typeparam name="T">The type of the elements of <paramref name="items"/>.</typeparam>
    /// <param name="items">The sequence whose elements are enqueued.</param>
    /// <returns>A <see cref="Queue{T}"/> that contains the elements of <paramref name="items"/>.</returns>
    public static Queue<T> ToQueue<T>(this IEnumerable<T> items)
    {
        // The BCL constructor pre-sizes the backing array when items is an ICollection<T>
        // and enqueues in iteration order, matching the previous element-by-element loop.
        return new Queue<T>(items);
    }
}
