// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics.CodeAnalysis;
using Headless.Checks;
using Microsoft.Extensions.Options;

namespace Headless.Testing;

/// <summary>
/// Thread-safe, mutable options holder implementing <see cref="IOptions{TOptions}"/>,
/// <see cref="IOptionsSnapshot{TOptions}"/>, and <see cref="IOptionsMonitor{TOptions}"/>, so integration tests sharing
/// one host can vary an options object per test and restore the previous or default value without booting another host.
/// </summary>
/// <remarks>
/// <see cref="Get"/> ignores the requested name and always returns <see cref="CurrentValue"/>. Listeners registered
/// through <see cref="OnChange"/> are notified on every <see cref="Set"/>, <see cref="CurrentValue"/> assignment,
/// <see cref="Reset"/>, <see cref="Use"/>, and scope disposal with <see cref="Options.DefaultName"/>.
/// </remarks>
/// <typeparam name="TOptions">The options type.</typeparam>
/// <param name="initialValue">The initial and default options instance restored by <see cref="Reset"/>.</param>
/// <exception cref="ArgumentNullException"><paramref name="initialValue"/> is <see langword="null"/>.</exception>
[PublicAPI]
public sealed class SwitchableOptions<
    [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor)] TOptions
>(TOptions initialValue) : IOptions<TOptions>, IOptionsSnapshot<TOptions>, IOptionsMonitor<TOptions>
    where TOptions : class
{
    private readonly Lock _listenersLock = new();
    private readonly List<ListenerRegistration> _listeners = [];
    private TOptions _currentValue = Argument.IsNotNull(initialValue);

    /// <summary>Gets the initial options instance restored by <see cref="Reset"/>.</summary>
    public TOptions DefaultValue { get; } = initialValue;

    /// <summary>Gets or sets the active options instance.</summary>
    /// <exception cref="ArgumentNullException">The assigned value is <see langword="null"/>.</exception>
    public TOptions CurrentValue
    {
        get => Volatile.Read(ref _currentValue);
        set => Set(value);
    }

    /// <inheritdoc />
    public TOptions Value => CurrentValue;

    /// <summary>Returns <see cref="CurrentValue"/> regardless of <paramref name="name"/>.</summary>
    public TOptions Get(string? name) => CurrentValue;

    /// <summary>Replaces <see cref="CurrentValue"/> with <paramref name="value"/> and notifies <see cref="OnChange"/> listeners.</summary>
    /// <param name="value">The new active options instance.</param>
    /// <exception cref="ArgumentNullException"><paramref name="value"/> is <see langword="null"/>.</exception>
    public void Set(TOptions value)
    {
        Argument.IsNotNull(value);
        Volatile.Write(ref _currentValue, value);
        _Notify(value);
    }

    /// <summary>Restores <see cref="CurrentValue"/> to <see cref="DefaultValue"/> and notifies <see cref="OnChange"/> listeners.</summary>
    public void Reset() => Set(DefaultValue);

    /// <summary>
    /// Replaces <see cref="CurrentValue"/> with <paramref name="value"/> and returns a scope whose disposal restores
    /// the value that was active before this call.
    /// </summary>
    /// <remarks>
    /// Supports nesting: disposing an inner scope restores the outer scope's value. Disposal is idempotent, so
    /// disposing the returned handle more than once never overwrites later changes.
    /// </remarks>
    /// <param name="value">The options instance to activate for the duration of the scope.</param>
    /// <returns>An <see cref="IDisposable"/> that restores the previous value on its first disposal.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="value"/> is <see langword="null"/>.</exception>
    public IDisposable Use(TOptions value)
    {
        Argument.IsNotNull(value);
        var previous = Interlocked.Exchange(ref _currentValue, value);

        try
        {
            _Notify(value);
        }
        catch
        {
            Volatile.Write(ref _currentValue, previous);
            throw;
        }

        return new Scope(this, previous);
    }

    /// <summary>
    /// Registers a listener invoked whenever <see cref="CurrentValue"/> changes via <see cref="Set"/>,
    /// <see cref="CurrentValue"/> assignment, <see cref="Reset"/>, <see cref="Use"/>, or scope disposal.
    /// </summary>
    /// <param name="listener">The callback to invoke with the new value and <see cref="Options.DefaultName"/>.</param>
    /// <returns>An <see cref="IDisposable"/> that unregisters the listener on disposal.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="listener"/> is <see langword="null"/>.</exception>
    public IDisposable OnChange(Action<TOptions, string?> listener)
    {
        Argument.IsNotNull(listener);

        var registration = new ListenerRegistration(this, listener);

        lock (_listenersLock)
        {
            _listeners.Add(registration);
        }

        return registration;
    }

    private void _Notify(TOptions value)
    {
        Action<TOptions, string?>[]? snapshot = null;

        lock (_listenersLock)
        {
            if (_listeners.Count > 0)
            {
                snapshot = new Action<TOptions, string?>[_listeners.Count];

                for (var i = 0; i < _listeners.Count; i++)
                {
                    snapshot[i] = _listeners[i].Listener;
                }
            }
        }

        if (snapshot is null)
        {
            return;
        }

        foreach (var listener in snapshot)
        {
            listener(value, Options.DefaultName);
        }
    }

    private void _RemoveListener(ListenerRegistration registration)
    {
        lock (_listenersLock)
        {
            _listeners.Remove(registration);
        }
    }

    private sealed class Scope(SwitchableOptions<TOptions> owner, TOptions previous) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                owner.Set(previous);
            }
        }
    }

    private sealed class ListenerRegistration(SwitchableOptions<TOptions> owner, Action<TOptions, string?> listener)
        : IDisposable
    {
        private int _disposed;

        public Action<TOptions, string?> Listener { get; } = listener;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                owner._RemoveListener(this);
            }
        }
    }
}
