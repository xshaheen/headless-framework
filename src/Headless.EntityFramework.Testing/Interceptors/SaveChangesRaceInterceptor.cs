// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Headless.EntityFramework.Testing;

/// <summary>
/// Runs an armed one-shot async callback right before the next <c>SaveChangesAsync</c> matching a predicate, so a test
/// can deterministically commit a competing write after a handler's read checks have passed and before its own write
/// reaches the database.
/// </summary>
/// <remarks>
/// The callback runs with <see cref="ExecutionContext.SuppressFlow"/> so it never inherits or mutates the caller's
/// ambient tenant, user, or request context; open a fresh scope inside the callback. The interceptor disarms
/// atomically before invoking the callback so the callback's own save never re-triggers it.
/// </remarks>
public class SaveChangesRaceInterceptor(Func<DbContext, bool> shouldFire) : SaveChangesInterceptor
{
    private readonly Func<DbContext, bool> _shouldFire = Argument.IsNotNull(shouldFire);
    private Func<CancellationToken, Task>? _beforeNextSave;
    private int _fired;

    /// <summary>Gets whether the armed callback has fired since creation or the last <see cref="Reset"/>.</summary>
    public bool Fired => Volatile.Read(ref _fired) == 1;

    /// <summary>Arms a one-shot callback to run before the next matching <c>SaveChangesAsync</c>.</summary>
    /// <param name="callback">The competing async work to execute before the save proceeds.</param>
    public void Arm(Func<CancellationToken, Task> callback)
    {
        Argument.IsNotNull(callback);
        Volatile.Write(ref _fired, 0);
        Volatile.Write(ref _beforeNextSave, callback);
    }

    /// <summary>Arms a one-shot callback to run before the next matching <c>SaveChangesAsync</c>.</summary>
    /// <param name="callback">The competing async work to execute before the save proceeds.</param>
    public void Arm(Func<Task> callback)
    {
        Argument.IsNotNull(callback);
        Arm(_ => callback());
    }

    /// <summary>Disarms any pending callback and resets <see cref="Fired"/> to <see langword="false"/>.</summary>
    public void Reset()
    {
        Volatile.Write(ref _beforeNextSave, null);
        Volatile.Write(ref _fired, 0);
    }

    /// <inheritdoc />
    public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default
    )
    {
        if (
            eventData.Context is { } context
            && Volatile.Read(ref _beforeNextSave) is { } callback
            && _shouldFire(context)
        )
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (Interlocked.CompareExchange(ref _beforeNextSave, value: null, comparand: callback) == callback)
            {
                Volatile.Write(ref _fired, 1);

                Task race;

                using (ExecutionContext.SuppressFlow())
                {
#pragma warning disable CA2016 // Already checked before disarming; once marked Fired, the callback itself must observe the token instead of Task.Run short-circuiting it.
                    race = Task.Run(() => callback(cancellationToken));
#pragma warning restore CA2016
                }

                await race.ConfigureAwait(false);
            }
        }

        return result;
    }
}

/// <summary>
/// A <see cref="SaveChangesRaceInterceptor"/> that fires before the next <c>SaveChangesAsync</c> containing a matching
/// <typeparamref name="TEntity"/> entry (by default any <see cref="EntityState.Added"/> or
/// <see cref="EntityState.Modified"/> entry).
/// </summary>
/// <typeparam name="TEntity">The entity type whose pending write triggers the armed callback.</typeparam>
/// <param name="entryFilter">
/// Optional filter over tracked <typeparamref name="TEntity"/> entries. Defaults to
/// <see cref="EntityState.Added"/> or <see cref="EntityState.Modified"/>.
/// </param>
public sealed class SaveChangesRaceInterceptor<TEntity>(Func<EntityEntry<TEntity>, bool>? entryFilter = null)
    : SaveChangesRaceInterceptor(_CreatePredicate(entryFilter))
    where TEntity : class
{
    private static Func<DbContext, bool> _CreatePredicate(Func<EntityEntry<TEntity>, bool>? entryFilter)
    {
        var filter = entryFilter ?? (static entry => entry.State is EntityState.Added or EntityState.Modified);

        return context => context.ChangeTracker.Entries<TEntity>().Any(filter);
    }
}
