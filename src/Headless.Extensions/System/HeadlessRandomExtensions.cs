// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Headless.Checks;

#pragma warning disable CA5394 // CA5394: Random is an insecure random number generator.
namespace System;

/// <summary>
/// Extension methods on <see cref="Random"/> for picking items from collections and shuffling them. The underlying
/// generator is not cryptographically secure; do not use for security-sensitive purposes.
/// </summary>
public static class HeadlessRandomExtensions
{
    extension(Random random)
    {
        /// <summary>Returns a uniformly random element of <paramref name="array"/>.</summary>
        /// <typeparam name="T">The element type.</typeparam>
        /// <param name="array">The non-empty span to pick from.</param>
        /// <returns>A randomly selected element of <paramref name="array"/>.</returns>
        /// <exception cref="ArgumentNullException">Thrown when <paramref name="random"/> is <see langword="null"/>.</exception>
        /// <exception cref="ArgumentException">Thrown when <paramref name="array"/> is empty.</exception>
        public T Pick<T>(params ReadOnlySpan<T> array)
        {
            Argument.IsNotNull(random);

            if (array.Length == 0)
            {
                throw new ArgumentException("Array is empty.", nameof(array));
            }

            var index = random.Next(0, array.Length);

            return array[index];
        }

        /// <summary>Returns a uniformly random element of <paramref name="array"/>.</summary>
        /// <typeparam name="T">The element type.</typeparam>
        /// <param name="array">The non-empty array to pick from.</param>
        /// <returns>A randomly selected element of <paramref name="array"/>.</returns>
        /// <exception cref="ArgumentNullException">Thrown when <paramref name="random"/> or <paramref name="array"/> is <see langword="null"/>.</exception>
        /// <exception cref="ArgumentException">Thrown when <paramref name="array"/> is empty.</exception>
        public T GetItem<T>(T[] array)
        {
            Argument.IsNotNull(random);
            Argument.IsNotNull(array);

            if (array.Length == 0)
            {
                throw new ArgumentException("Array is empty.", nameof(array));
            }

            var index = random.Next(0, array.Length);

            return array[index];
        }

        /// <summary>Returns a uniformly random element of <paramref name="list"/>.</summary>
        /// <typeparam name="T">The element type.</typeparam>
        /// <param name="list">The non-empty list to pick from.</param>
        /// <returns>A randomly selected element of <paramref name="list"/>.</returns>
        /// <exception cref="ArgumentNullException">Thrown when <paramref name="random"/> or <paramref name="list"/> is <see langword="null"/>.</exception>
        /// <exception cref="ArgumentException">Thrown when <paramref name="list"/> is empty.</exception>
        [OverloadResolutionPriority(-2)]
        public T GetItem<T>(IList<T> list)
        {
            Argument.IsNotNull(random);
            Argument.IsNotNull(list);

            if (list.Count == 0)
            {
                throw new ArgumentException("List is empty.", nameof(list));
            }

            var index = random.Next(0, list.Count);

            return list[index];
        }

        /// <summary>Returns a uniformly random element of <paramref name="list"/>.</summary>
        /// <typeparam name="T">The element type.</typeparam>
        /// <param name="list">The non-empty collection to pick from.</param>
        /// <returns>A randomly selected element of <paramref name="list"/>.</returns>
        /// <exception cref="ArgumentNullException">Thrown when <paramref name="random"/> or <paramref name="list"/> is <see langword="null"/>.</exception>
        /// <exception cref="ArgumentException">Thrown when <paramref name="list"/> is empty.</exception>
        /// <remarks>
        /// This overload performs an O(n) traversal via <see cref="System.Linq.Enumerable.ElementAt{TSource}(System.Collections.Generic.IEnumerable{TSource}, int)"/>
        /// to reach the selected index because <see cref="ICollection{T}"/> does not expose index-based access.
        /// For large collections, prefer the <c>IList&lt;T&gt;</c>, array, or <c>ReadOnlySpan&lt;T&gt;</c> overloads,
        /// which index directly in O(1).
        /// </remarks>
        [OverloadResolutionPriority(-4)]
        public T GetItem<T>(ICollection<T> list)
        {
            Argument.IsNotNull(random);
            Argument.IsNotNull(list);

            if (list.Count == 0)
            {
                throw new ArgumentException("List is empty.", nameof(list));
            }

            var index = random.Next(0, list.Count);

            return list.ElementAt(index);
        }

        /// <summary>Returns a uniformly random element of <paramref name="list"/>.</summary>
        /// <typeparam name="T">The element type.</typeparam>
        /// <param name="list">The non-empty span to pick from.</param>
        /// <returns>A randomly selected element of <paramref name="list"/>.</returns>
        /// <exception cref="ArgumentNullException">Thrown when <paramref name="random"/> is <see langword="null"/>.</exception>
        /// <exception cref="ArgumentException">Thrown when <paramref name="list"/> is empty.</exception>
        public T GetItem<T>(ReadOnlySpan<T> list)
        {
            Argument.IsNotNull(random);

            if (list.Length == 0)
            {
                throw new ArgumentException("List is empty.", nameof(list));
            }

            var index = random.Next(0, list.Length);

            return list[index];
        }

        /// <summary>Returns a uniformly random element of <paramref name="list"/>.</summary>
        /// <typeparam name="T">The element type.</typeparam>
        /// <param name="list">The non-empty memory region to pick from.</param>
        /// <returns>A randomly selected element of <paramref name="list"/>.</returns>
        /// <exception cref="ArgumentNullException">Thrown when <paramref name="random"/> is <see langword="null"/>.</exception>
        /// <exception cref="ArgumentException">Thrown when <paramref name="list"/> is empty.</exception>
        public T GetItem<T>(ReadOnlyMemory<T> list)
        {
            Argument.IsNotNull(random);

            if (list.Length == 0)
            {
                throw new ArgumentException("List is empty.", nameof(list));
            }

            var index = random.Next(0, list.Length);

            return list.Span[index];
        }

        /// <summary>Returns a uniformly random element of <paramref name="list"/>.</summary>
        /// <typeparam name="T">The element type.</typeparam>
        /// <param name="list">The non-empty read-only list to pick from.</param>
        /// <returns>A randomly selected element of <paramref name="list"/>.</returns>
        /// <exception cref="ArgumentNullException">Thrown when <paramref name="random"/> or <paramref name="list"/> is <see langword="null"/>.</exception>
        /// <exception cref="ArgumentException">Thrown when <paramref name="list"/> is empty.</exception>
        [OverloadResolutionPriority(-1)]
        public T GetItem<T>(IReadOnlyList<T> list)
        {
            Argument.IsNotNull(random);
            Argument.IsNotNull(list);

            if (list.Count == 0)
            {
                throw new ArgumentException("List is empty.", nameof(list));
            }

            var index = random.Next(0, list.Count);

            return list[index];
        }

        /// <summary>Returns a uniformly random element of <paramref name="list"/>.</summary>
        /// <typeparam name="T">The element type.</typeparam>
        /// <param name="list">The non-empty read-only collection to pick from.</param>
        /// <returns>A randomly selected element of <paramref name="list"/>.</returns>
        /// <exception cref="ArgumentNullException">Thrown when <paramref name="random"/> or <paramref name="list"/> is <see langword="null"/>.</exception>
        /// <exception cref="ArgumentException">Thrown when <paramref name="list"/> is empty.</exception>
        /// <remarks>
        /// This overload performs an O(n) traversal via <see cref="System.Linq.Enumerable.ElementAt{TSource}(System.Collections.Generic.IEnumerable{TSource}, int)"/>
        /// to reach the selected index because <see cref="IReadOnlyCollection{T}"/> does not expose index-based access.
        /// For large collections, prefer the <c>IReadOnlyList&lt;T&gt;</c>, array, or <c>ReadOnlySpan&lt;T&gt;</c> overloads,
        /// which index directly in O(1).
        /// </remarks>
        [OverloadResolutionPriority(-3)]
        public T GetItem<T>(IReadOnlyCollection<T> list)
        {
            Argument.IsNotNull(random);
            Argument.IsNotNull(list);

            if (list.Count == 0)
            {
                throw new ArgumentException("List is empty.", nameof(list));
            }

            var index = random.Next(0, list.Count);

            return list.ElementAt(index);
        }

        /// <summary>Returns a uniformly random element of <paramref name="set"/>.</summary>
        /// <typeparam name="T">The element type.</typeparam>
        /// <param name="set">The non-empty set to pick from.</param>
        /// <returns>A randomly selected element of <paramref name="set"/>.</returns>
        /// <exception cref="ArgumentNullException">Thrown when <paramref name="random"/> or <paramref name="set"/> is <see langword="null"/>.</exception>
        /// <exception cref="ArgumentException">Thrown when <paramref name="set"/> is empty.</exception>
        public T GetItem<T>(HashSet<T> set)
        {
            Argument.IsNotNull(random);
            Argument.IsNotNull(set);

            if (set.Count == 0)
            {
                throw new ArgumentException("List is empty.", nameof(set));
            }

            var index = random.Next(0, set.Count);

            return set.ElementAt(index);
        }

        /// <summary>Returns a uniformly random element of <paramref name="objects"/>.</summary>
        /// <typeparam name="T">The element type.</typeparam>
        /// <param name="objects">The non-empty span to pick from.</param>
        /// <returns>A randomly selected element of <paramref name="objects"/>.</returns>
        /// <exception cref="ArgumentNullException">Thrown when <paramref name="random"/> is <see langword="null"/>.</exception>
        /// <exception cref="ArgumentException">Thrown when <paramref name="objects"/> is empty.</exception>
        public T GetRandomOf<T>(params ReadOnlySpan<T> objects)
        {
            Argument.IsNotNull(random);
            Argument.IsNotEmpty(objects);

            return objects[random.Next(0, objects.Length)];
        }

        /// <summary>Returns a uniformly random element of <paramref name="list"/>.</summary>
        /// <typeparam name="T">The element type.</typeparam>
        /// <param name="list">The non-empty list to pick from.</param>
        /// <returns>A randomly selected element of <paramref name="list"/>.</returns>
        /// <exception cref="ArgumentNullException">Thrown when <paramref name="random"/> or <paramref name="list"/> is <see langword="null"/>.</exception>
        /// <exception cref="ArgumentException">Thrown when <paramref name="list"/> is empty.</exception>
        public T GetRandomOfList<T>(IList<T> list)
        {
            Argument.IsNotNull(random);
            Argument.IsNotNullOrEmpty(list);

            return list[random.Next(0, list.Count)];
        }

        /// <summary>Returns a new list containing every element of <paramref name="items"/> in a uniformly shuffled order.</summary>
        /// <typeparam name="T">The element type.</typeparam>
        /// <param name="items">The non-empty sequence to shuffle.</param>
        /// <returns>A new <see cref="List{T}"/> containing the elements of <paramref name="items"/> in random order.</returns>
        /// <exception cref="ArgumentNullException">Thrown when <paramref name="random"/> or <paramref name="items"/> is <see langword="null"/>.</exception>
        /// <exception cref="ArgumentException">Thrown when <paramref name="items"/> is empty.</exception>
        public List<T> GenerateRandomizedList<T>(IEnumerable<T> items)
        {
            Argument.IsNotNull(random);
            Argument.IsNotNull(items);

            var result = items.ToList();
            Argument.IsNotEmpty(result, paramName: nameof(items));

            random.Shuffle(CollectionsMarshal.AsSpan(result));

            return result;
        }
    }
}
