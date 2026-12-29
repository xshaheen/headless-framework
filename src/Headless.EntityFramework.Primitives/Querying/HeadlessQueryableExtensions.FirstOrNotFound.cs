// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless;
using Headless.Checks;
using Headless.Primitives;

namespace Microsoft.EntityFrameworkCore;

public static partial class HeadlessQueryableExtensions
{
    /// <summary>
    /// Returns the first element of the query, or throws <paramref name="orError"/> when the query is empty.
    /// </summary>
    /// <remarks>
    /// Use it for projections and other queries that <c>FirstByIdAsync</c> cannot express, so the not-found failure
    /// is the same: <c>query.Where(x =&gt; x.Id == id).Select(x =&gt; new View { … }).FirstOrNotFoundAsync(CountryErrors.NotFound(), ct)</c>.
    /// The element type is a reference type because a default value type cannot be told apart from a match.
    /// </remarks>
    /// <typeparam name="T">The element type of the query, typically a projection.</typeparam>
    /// <param name="source">The source queryable, already filtered to the wanted row.</param>
    /// <param name="orError">
    /// The error to throw, such as <c>OrderErrors.NotFound()</c>. The response shows its code and message, so neither
    /// names the key.
    /// </param>
    /// <param name="cancellationToken">A token to observe while waiting for the task to complete.</param>
    /// <returns>The first element of the query.</returns>
    /// <exception cref="Headless.Primitives.NotFoundException">The query returns no element.</exception>
    public static async ValueTask<T> FirstOrNotFoundAsync<T>(
        this IQueryable<T> source,
        NotFoundError orError,
        CancellationToken cancellationToken = default
    )
        where T : class
    {
        Argument.IsNotNull(orError);

        var item = await source.FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);

        return item ?? throw orError;
    }
}
