// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics.CodeAnalysis;
using System.Runtime.ExceptionServices;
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
public sealed class SwitchableOptions<
    [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor)] TOptions
>(TOptions initialValue) : IOptions<TOptions>, IOptionsSnapshot<TOptions>, IOptionsMonitor<TOptions>
    where TOptions : class
{
    private readonly Lock _stateLock = new();
    private readonly List<Scope> _scopes = [];
    private readonly Lock _listenersLock = new();
    private readonly List<ListenerRegistration> _listeners = [];
    private TOptions _baseValue = Argument.IsNotNull(initialValue);
    private TOptions _currentValue = initialValue;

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

    /// <summary>
    /// Replaces <see cref="CurrentValue"/> and the base value with <paramref name="value"/>, clears any active
    /// <see cref="Use"/> scopes so their later disposal becomes a no-op, and notifies <see cref="OnChange"/> listeners.
    /// </summary>
    /// <param name="value">The new active options instance.</param>
    /// <exception cref="ArgumentNullException"><paramref name="value"/> is <see langword="null"/>.</exception>
    public void Set(TOptions value)
    {
        Argument.IsNotNull(value);

        lock (_stateLock)
        {
            _baseValue = value;
            _scopes.Clear();
            Volatile.Write(ref _currentValue, value);
        }

        _Notify(value);
    }

    /// <summary>Restores <see cref="CurrentValue"/> to <see cref="DefaultValue"/> and notifies <see cref="OnChange"/> listeners.</summary>
    public void Reset() => Set(DefaultValue);

    /// <summary>
    /// Replaces <see cref="CurrentValue"/> with <paramref name="value"/> and returns a scope whose disposal restores
    /// the remaining active scope (or base value).
    /// </summary>
    /// <remarks>
    /// Supports nested and out-of-order disposal: disposing a non-top scope removes only its entry while leaving the
    /// active top scope intact; disposing the top scope restores the next active scope or base value. Disposal is
    /// idempotent, so disposing the returned handle more than once never overwrites later changes.
    /// </remarks>
    /// <param name="value">The options instance to activate for the duration of the scope.</param>
    /// <returns>An <see cref="IDisposable"/> that removes this scope on its first disposal.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="value"/> is <see langword="null"/>.</exception>
    public IDisposable Use(TOptions value)
    {
        Argument.IsNotNull(value);

        var scope = new Scope(this, value);

        lock (_stateLock)
        {
            _scopes.Add(scope);
            Volatile.Write(ref _currentValue, value);
        }

        var (notified, errors) = _NotifyCore(value);

        if (errors is null)
        {
            return scope;
        }

        TOptions? restored = null;

        lock (_stateLock)
        {
            var index = _scopes.IndexOf(scope);

            if (index >= 0)
            {
                var wasTop = index == _scopes.Count - 1;
                _scopes.RemoveAt(index);

                if (wasTop)
                {
                    restored = _scopes.Count > 0 ? _scopes[^1].Value : _baseValue;
                    Volatile.Write(ref _currentValue, restored);
                }
            }
        }

        if (restored is not null && notified is not null)
        {
            foreach (var listener in notified)
            {
                try
                {
                    listener(restored, Options.DefaultName);
                }
#pragma warning disable CA1031 // Collect rollback listener failures alongside the primary failure so all notified listeners see the restored value.
                catch (Exception e)
#pragma warning restore CA1031
                {
                    errors.Add(e);
                }
            }
        }

        _ThrowErrors(errors);
        return scope;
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

    private void _DisposeScope(Scope scope)
    {
        TOptions? restored = null;

        lock (_stateLock)
        {
            var index = _scopes.IndexOf(scope);

            if (index < 0)
            {
                return;
            }

            var wasTop = index == _scopes.Count - 1;
            _scopes.RemoveAt(index);

            if (wasTop)
            {
                restored = _scopes.Count > 0 ? _scopes[^1].Value : _baseValue;
                Volatile.Write(ref _currentValue, restored);
            }
        }

        if (restored is not null)
        {
            _Notify(restored);
        }
    }

    private void _Notify(TOptions value)
    {
        var (_, errors) = _NotifyCore(value);

        if (errors is not null)
        {
            _ThrowErrors(errors);
        }
    }

    private (List<Action<TOptions, string?>>? Succeeded, List<Exception>? Errors) _NotifyCore(TOptions value)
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
            return (null, null);
        }

        List<Action<TOptions, string?>>? succeeded = null;
        List<Exception>? errors = null;

        foreach (var listener in snapshot)
        {
            try
            {
                listener(value, Options.DefaultName);
                succeeded ??= [];
                succeeded.Add(listener);
            }
#pragma warning disable CA1031 // Notify every registered listener and aggregate failures rather than leaving later listeners out of sync.
            catch (Exception e)
#pragma warning restore CA1031
            {
                errors ??= [];
                errors.Add(e);
            }
        }

        return (succeeded, errors);
    }

    private static void _ThrowErrors(List<Exception> errors)
    {
        if (errors.Count == 1)
        {
            ExceptionDispatchInfo.Capture(errors[0]).Throw();
        }

        throw new AggregateException(errors);
    }

    private void _RemoveListener(ListenerRegistration registration)
    {
        lock (_listenersLock)
        {
            _listeners.Remove(registration);
        }
    }

    private sealed class Scope(SwitchableOptions<TOptions> owner, TOptions value) : IDisposable
    {
        private int _disposed;

        public TOptions Value { get; } = value;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                owner._DisposeScope(this);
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
