// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Headless.Idempotency;

/// <summary>Single-tag convenience helpers over <see cref="IIdempotentOperations" /> and <see cref="UnitOfWorkIdempotency" />.</summary>
[PublicAPI]
[SuppressMessage(
    "Naming",
    "CA1708:Identifiers should differ by more than case",
    Justification = "C# 14 extension member blocks emit compiler-generated marker members differing only by case."
)]
public static class IdempotentOperationsTagExtensions
{
    extension(IIdempotentOperations operations)
    {
        /// <summary>
        /// Associates a single caller-supplied <paramref name="tag" /> with the admitted operation's record in its own
        /// committed transaction.
        /// </summary>
        /// <param name="admission">The admitted operation.</param>
        /// <param name="tag">The tag to associate with the record.</param>
        /// <param name="cancellationToken">Token used to cancel the store calls before the commit.</param>
        /// <returns>A task that completes when the tag is committed.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="operations" /> or <paramref name="admission" /> is <see langword="null" />.</exception>
        /// <exception cref="ArgumentException">The admission is not admitted, or <paramref name="tag" /> is invalid.</exception>
        /// <exception cref="StaleAdmissionException">The attempt no longer owns the key; nothing was stored.</exception>
        public ValueTask AddTagAsync(
            IdempotentAdmission admission,
            string tag,
            CancellationToken cancellationToken = default
        )
        {
            Argument.IsNotNull(operations);

            return operations.AddTagsAsync(admission, [tag], cancellationToken);
        }
    }

    extension(UnitOfWorkIdempotency idempotency)
    {
        /// <summary>
        /// Associates a single caller-supplied <paramref name="tag" /> with the admitted operation's record inside the
        /// bound unit's transaction.
        /// </summary>
        /// <param name="admission">The admitted operation.</param>
        /// <param name="tag">The tag to associate with the record.</param>
        /// <param name="cancellationToken">Token used to cancel the store commands.</param>
        /// <returns>A task that completes when the tag is written.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="idempotency" /> or <paramref name="admission" /> is <see langword="null" />.</exception>
        /// <exception cref="ArgumentException">The admission is not admitted, or <paramref name="tag" /> is invalid.</exception>
        /// <exception cref="InvalidOperationException">The bound unit is no longer active or cannot host the write.</exception>
        /// <exception cref="StaleAdmissionException">The attempt no longer owns the key; nothing was written.</exception>
        public ValueTask AddTagAsync(
            IdempotentAdmission admission,
            string tag,
            CancellationToken cancellationToken = default
        )
        {
            Argument.IsNotNull(idempotency);

            return idempotency.AddTagsAsync(admission, [tag], cancellationToken);
        }
    }
}
