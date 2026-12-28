// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Threading;

/// <summary>
/// A value that flows with the async execution context and is overridden for a scope: <see cref="Push"/> makes a
/// value current until the returned handle is disposed.
/// </summary>
/// <typeparam name="T">
/// The value type. Use a nullable value type (<c>AmbientValue&lt;MyStruct?&gt;</c>) when "no scope is open" must be
/// told apart from a pushed <see langword="default"/>.
/// </typeparam>
/// <remarks>
/// <para>
/// Each <see cref="Push"/> opens a frame on a chain. <see cref="Current"/> is the value of the innermost frame that is
/// still open in this flow, or <see langword="default"/> when none is. A task started inside a scope inherits it, like
/// any <see cref="AsyncLocal{T}"/>.
/// </para>
/// <para>
/// Disposing a handle closes its frame in every flow that inherited it, so a task that outlives the scope stops seeing
/// the value. Handles may be disposed in any order: closing an outer frame first leaves an inner one current, and
/// closing an inner frame makes the nearest open frame current again. Disposing a handle twice does nothing, and
/// disposal never throws.
/// </para>
/// <para>
/// Each instance is its own slot. Keep one instance per concept, in a <see langword="static"/> field or a singleton
/// service, so every reader sees the scopes every writer opens.
/// </para>
/// </remarks>
public sealed class AmbientValue<T>
{
    private readonly AsyncLocal<Frame?> _frame = new();

    /// <summary>
    /// Gets the value of the innermost open scope in the current flow, or <see langword="default"/> when no scope is open.
    /// </summary>
    public T? Current
    {
        get
        {
            var open = _FindOpen(_frame.Value);
            if (open is not null)
            {
                _CompactClosedAncestors(open, walkOpenAncestors: false);
                return open.Value;
            }

            return default;
        }
    }

    /// <summary>Makes <paramref name="value"/> current in this flow until the returned handle is disposed.</summary>
    /// <param name="value">The value to make current. <see langword="default"/> hides the value of an outer scope.</param>
    /// <returns>A handle that closes the scope in this flow and in every flow that inherited it.</returns>
    public IDisposable Push(T? value)
    {
        // The new frame links to the nearest open frame, not to the raw slot, so a closed frame a child flow still
        // points at is never reopened as this frame's parent. Walk the open ancestor chain to compact closed runs even
        // behind still-open frames so sliding-window handoffs never accumulate closed frames.
        var parent = _FindOpen(_frame.Value);
        if (parent is not null)
        {
            _CompactClosedAncestors(parent, walkOpenAncestors: true);
        }

        var frame = new Frame(this, value, parent);
        _frame.Value = frame;

        return frame;
    }

    private static Frame? _FindOpen(Frame? frame)
    {
        while (frame is { IsClosed: true })
        {
            frame = frame.Parent;
        }

        return frame;
    }

    private static void _CompactClosedAncestors(Frame frame, bool walkOpenAncestors)
    {
        Frame? current = frame;

        while (current is not null)
        {
            var parent = current.Parent;
            if (parent is not { IsClosed: true })
            {
                if (!walkOpenAncestors)
                {
                    return;
                }

                current = parent;
                continue;
            }

            var openAncestor = _FindOpen(parent);
            if (current.TryUpdateParent(parent, openAncestor))
            {
                if (!walkOpenAncestors)
                {
                    return;
                }

                current = openAncestor;
            }
        }
    }

    private sealed class Frame(AmbientValue<T> owner, T? value, Frame? parent) : IDisposable
    {
#pragma warning disable CA2213 // False positive: a frame links to its enclosing scope without owning its lifetime.
        private Frame? _parent = parent;
#pragma warning restore CA2213
        private int _closed;

        public T? Value { get; } = value;

        public Frame? Parent => Volatile.Read(ref _parent);

        public bool IsClosed => Volatile.Read(ref _closed) != 0;

        public bool TryUpdateParent(Frame? expected, Frame? updated)
        {
            return ReferenceEquals(Interlocked.CompareExchange(ref _parent, updated, expected), expected);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _closed, 1) != 0)
            {
                return;
            }

            // Other flows that inherited this frame skip it on their next read. This flow's slot moves only while it
            // still points here, so an inner scope that is still open stays current.
            if (ReferenceEquals(owner._frame.Value, this))
            {
                owner._frame.Value = _FindOpen(Parent);
            }
        }
    }
}
