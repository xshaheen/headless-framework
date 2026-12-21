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
/// <param name="faultPoint">
/// Whether to throw before the save reaches the database or after its commands executed. Defaults to
/// <see cref="DbFaultPoint.BeforeExecution"/>. After execution, <paramref name="shouldFire"/> sees the change tracker
/// as the save left it, so entries are no longer <c>Added</c> or <c>Modified</c>.
/// </param>
/// <param name="armed">
/// Whether the interceptor starts armed. Pass <see langword="false"/> to attach the interceptor during shared-host
/// setup and call <see cref="Arm"/> right before the save under test. Defaults to <see langword="true"/>.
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
    int skipMatches = 0,
    DbFaultPoint faultPoint = DbFaultPoint.BeforeExecution,
    bool armed = true
) : SaveChangesInterceptor
{
    private readonly Func<DbContext, Exception> _exceptionFactory = Argument.IsNotNull(exceptionFactory);
    private readonly Func<DbContext, bool>? _shouldFire = shouldFire;
    private readonly int _maxFailures = Argument.IsPositive(maxFailures);
    private readonly int _skipMatches = Argument.IsPositiveOrZero(skipMatches);
    private readonly DbFaultPoint _faultPoint = Argument.IsInEnum(faultPoint);
    private int _armed = armed ? 1 : 0;
    private int _matchedCount;
    private int _failureCount;

    /// <summary>Gets whether the interceptor is currently armed to match and fail saves.</summary>
    public bool IsArmed => Volatile.Read(ref _armed) != 0;

    /// <summary>Gets how many armed matching saves have been observed since creation or the last <see cref="Reset"/>.</summary>
    public int MatchedCount => Volatile.Read(ref _matchedCount);

    /// <summary>Gets how many matching saves have been failed since creation or the last <see cref="Reset"/>.</summary>
    public int FailureCount => Volatile.Read(ref _failureCount);

    /// <summary>Gets whether at least one matching save has been failed.</summary>
    public bool Fired => FailureCount > 0;

    /// <summary>Arms the interceptor so subsequent matching saves are counted and failed.</summary>
    public void Arm() => Volatile.Write(ref _armed, 1);

    /// <summary>Disarms the interceptor so subsequent saves pass through without affecting counts.</summary>
    public void Disarm() => Volatile.Write(ref _armed, 0);

    /// <summary>Resets <see cref="MatchedCount"/> and <see cref="FailureCount"/> to zero so the interceptor can fail again.</summary>
    public void Reset()
    {
        Volatile.Write(ref _matchedCount, 0);
        Volatile.Write(ref _failureCount, 0);
    }

    /// <inheritdoc />
    public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
    {
        _MaybeThrow(eventData.Context, DbFaultPoint.BeforeExecution);
        return result;
    }

    /// <inheritdoc />
    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default
    )
    {
        _MaybeThrow(eventData.Context, DbFaultPoint.BeforeExecution);
        return ValueTask.FromResult(result);
    }

    /// <inheritdoc />
    public override int SavedChanges(SaveChangesCompletedEventData eventData, int result)
    {
        _MaybeThrow(eventData.Context, DbFaultPoint.AfterExecution);
        return result;
    }

    /// <inheritdoc />
    public override ValueTask<int> SavedChangesAsync(
        SaveChangesCompletedEventData eventData,
        int result,
        CancellationToken cancellationToken = default
    )
    {
        _MaybeThrow(eventData.Context, DbFaultPoint.AfterExecution);
        return ValueTask.FromResult(result);
    }

    private void _MaybeThrow(DbContext? context, DbFaultPoint point)
    {
        if (
            Volatile.Read(ref _armed) == 0
            || point != _faultPoint
            || context is null
            || (_shouldFire is not null && !_shouldFire(context))
        )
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
/// <param name="faultPoint">
/// Whether to throw before the save reaches the database or after its commands executed. Defaults to
/// <see cref="DbFaultPoint.BeforeExecution"/>. After execution the default filter matches any tracked
/// <typeparamref name="TEntity"/> entry, because a completed save has already reset entry states.
/// </param>
/// <param name="armed">
/// Whether the interceptor starts armed. Pass <see langword="false"/> to attach the interceptor during shared-host
/// setup and call <see cref="SaveChangesFailureInterceptor.Arm"/> right before the save under test. Defaults to
/// <see langword="true"/>.
/// </param>
[PublicAPI]
public sealed class SaveChangesFailureInterceptor<TEntity>(
    Func<DbContext, Exception> exceptionFactory,
    Func<EntityEntry<TEntity>, bool>? entryFilter = null,
    int maxFailures = 1,
    int skipMatches = 0,
    DbFaultPoint faultPoint = DbFaultPoint.BeforeExecution,
    bool armed = true
)
    : SaveChangesFailureInterceptor(
        exceptionFactory,
        _CreatePredicate(entryFilter, faultPoint),
        maxFailures,
        skipMatches,
        faultPoint,
        armed
    )
    where TEntity : class
{
    private static Func<DbContext, bool> _CreatePredicate(
        Func<EntityEntry<TEntity>, bool>? entryFilter,
        DbFaultPoint faultPoint
    )
    {
        var filter = entryFilter
            ?? (
                faultPoint == DbFaultPoint.AfterExecution
                    ? static _ => true
                    : static entry => entry.State is EntityState.Added or EntityState.Modified
            );

        return context => context.ChangeTracker.Entries<TEntity>().Any(filter);
    }
}
