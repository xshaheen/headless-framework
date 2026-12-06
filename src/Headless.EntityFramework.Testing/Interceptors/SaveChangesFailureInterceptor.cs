// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Headless.EntityFramework.Testing;

/// <summary>
/// Fails matching <c>SaveChanges</c> / <c>SaveChangesAsync</c> calls with a caller-supplied exception (optionally
/// skipping the first <paramref name="skipMatches"/> matching saves), so tests can verify retry handling, rollback
/// atomicity, and best-effort error paths without breaking the underlying database connection.
/// </summary>
/// <param name="exceptionFactory">Creates the exception to throw for each failed save.</param>
/// <param name="shouldFire">
/// Optional predicate selecting saves to fail. When <see langword="null"/>, every save matches.
/// </param>
/// <param name="maxFailures">Maximum number of matching saves to fail. Must be at least 1. Defaults to 1.</param>
/// <param name="skipMatches">
/// Number of matching saves to let succeed before failing. Must be at least 0. Defaults to 0.
/// </param>
/// <exception cref="ArgumentNullException"><paramref name="exceptionFactory"/> is <see langword="null"/>.</exception>
/// <exception cref="ArgumentOutOfRangeException">
/// <paramref name="maxFailures"/> is less than 1 or <paramref name="skipMatches"/> is negative.
/// </exception>
[PublicAPI]
public class SaveChangesFailureInterceptor(
    Func<DbContext, Exception> exceptionFactory,
    Func<DbContext, bool>? shouldFire = null,
    int maxFailures = 1,
    int skipMatches = 0
) : SaveChangesInterceptor
{
    private readonly Func<DbContext, Exception> _exceptionFactory = Argument.IsNotNull(exceptionFactory);
    private readonly Func<DbContext, bool>? _shouldFire = shouldFire;
    private readonly int _maxFailures = Argument.IsPositive(maxFailures);
    private readonly int _skipMatches = Argument.IsPositiveOrZero(skipMatches);
    private int _matchedCount;
    private int _failureCount;

    /// <summary>Gets how many matching saves have been observed since creation or the last <see cref="Reset"/>.</summary>
    public int MatchedCount => Volatile.Read(ref _matchedCount);

    /// <summary>Gets how many matching saves have been failed since creation or the last <see cref="Reset"/>.</summary>
    public int FailureCount => Volatile.Read(ref _failureCount);

    /// <summary>Gets whether at least one matching save has been failed.</summary>
    public bool Fired => FailureCount > 0;

    /// <summary>Resets <see cref="MatchedCount"/> and <see cref="FailureCount"/> to zero so the interceptor can fail again.</summary>
    public void Reset()
    {
        Volatile.Write(ref _matchedCount, 0);
        Volatile.Write(ref _failureCount, 0);
    }

    /// <inheritdoc />
    public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
    {
        _MaybeThrow(eventData.Context);
        return result;
    }

    /// <inheritdoc />
    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default
    )
    {
        _MaybeThrow(eventData.Context);
        return ValueTask.FromResult(result);
    }

    private void _MaybeThrow(DbContext? context)
    {
        if (context is null || (_shouldFire is not null && !_shouldFire(context)))
        {
            return;
        }

        var matchNumber = Interlocked.Increment(ref _matchedCount);

        if (matchNumber <= _skipMatches)
        {
            return;
        }

        if (_TryClaimFailureSlot())
        {
            throw _exceptionFactory(context);
        }
    }

    private bool _TryClaimFailureSlot()
    {
        while (true)
        {
            var current = Volatile.Read(ref _failureCount);

            if (current >= _maxFailures)
            {
                return false;
            }

            if (Interlocked.CompareExchange(ref _failureCount, current + 1, current) == current)
            {
                return true;
            }
        }
    }
}

/// <summary>
/// A <see cref="SaveChangesFailureInterceptor"/> that fails saves containing a matching <typeparamref name="TEntity"/>
/// entry (by default any <see cref="EntityState.Added"/> or <see cref="EntityState.Modified"/> entry).
/// </summary>
/// <typeparam name="TEntity">The entity type whose pending write triggers the failure.</typeparam>
/// <param name="exceptionFactory">Creates the exception to throw for each failed save.</param>
/// <param name="entryFilter">
/// Optional filter over tracked <typeparamref name="TEntity"/> entries. Defaults to
/// <see cref="EntityState.Added"/> or <see cref="EntityState.Modified"/>.
/// </param>
/// <param name="maxFailures">Maximum number of matching saves to fail. Must be at least 1. Defaults to 1.</param>
/// <param name="skipMatches">
/// Number of matching saves to let succeed before failing. Must be at least 0. Defaults to 0.
/// </param>
[PublicAPI]
public sealed class SaveChangesFailureInterceptor<TEntity>(
    Func<DbContext, Exception> exceptionFactory,
    Func<EntityEntry<TEntity>, bool>? entryFilter = null,
    int maxFailures = 1,
    int skipMatches = 0
) : SaveChangesFailureInterceptor(exceptionFactory, _CreatePredicate(entryFilter), maxFailures, skipMatches)
    where TEntity : class
{
    private static Func<DbContext, bool> _CreatePredicate(Func<EntityEntry<TEntity>, bool>? entryFilter)
    {
        var filter = entryFilter ?? (static entry => entry.State is EntityState.Added or EntityState.Modified);

        return context => context.ChangeTracker.Entries<TEntity>().Any(filter);
    }
}
