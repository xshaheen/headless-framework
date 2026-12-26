// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Headless.Checks;

namespace System.Collections.Generic;

[PublicAPI]
public static class HeadlessConcurrentQueueExtensions
{
    extension<T>(ConcurrentQueue<T> queue)
    {
        /// <summary>Adds the elements of the specified span to the end of the <see cref="ConcurrentQueue{T}"/>.</summary>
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

        /// <summary>Adds the elements of the specified list to the end of the <see cref="ConcurrentQueue{T}"/>.</summary>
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

        /// <summary>Adds the elements of the specified sequence to the end of the <see cref="ConcurrentQueue{T}"/>.</summary>
        /// <param name="items">The elements to enqueue.</param>
        /// <exception cref="ArgumentNullException">
        /// Thrown when <paramref name="queue"/> or <paramref name="items"/> is <see langword="null"/>.
        /// </exception>
        public void EnqueueRange(IEnumerable<T> items)
        {
            Argument.IsNotNull(queue);
            Argument.IsNotNull(items);

            foreach (var item in items)
            {
                queue.Enqueue(item);
            }
        }
    }
}
