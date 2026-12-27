// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Headless.Dashboard;

/// <summary>
/// The name under which this node registers itself with a discovery backend that addresses nodes by name
/// alone, with no namespace (Consul, Coordination). A discovery package registers it; forwarding reads
/// <see cref="Name"/> on each check to recognize this node in the list discovery returns, never call it as a peer, and
/// verify that signed calls are addressed to this node. Kubernetes discovery does not register it, because a Service
/// spreads calls over its pods and names no single node.
/// </summary>
[PublicAPI]
public sealed class CurrentNodeIdentity
{
    private readonly Func<string?>? _nameProvider;

    /// <summary>Creates an identity with a fixed node name.</summary>
    /// <param name="name">The current node's registered name, or <see langword="null"/> when the backend assigns one.</param>
    public CurrentNodeIdentity(string? name)
    {
        Name = name;
    }

    /// <summary>
    /// Creates an identity whose name is resolved on each read of <see cref="Name"/>, for backends whose node id is
    /// assigned after startup or rejoined after a membership lapse. Because a node's name does not change while its
    /// process runs, <see cref="Name"/> keeps the last non-null value <paramref name="nameProvider"/> returned while
    /// it returns <see langword="null"/>.
    /// </summary>
    /// <param name="nameProvider">Returns the current node's registered name, or <see langword="null"/> when not yet known.</param>
    /// <exception cref="ArgumentNullException"><paramref name="nameProvider"/> is <see langword="null"/>.</exception>
    public CurrentNodeIdentity(Func<string?> nameProvider)
    {
        Argument.IsNotNull(nameProvider);
        _nameProvider = nameProvider;
    }

    /// <summary>
    /// Gets the current node's registered name, keeping the last non-null value returned by the provider while it
    /// returns <see langword="null"/>, or <see langword="null"/> when no name has been observed yet.
    /// </summary>
    public string? Name
    {
        get
        {
            if (_nameProvider is not null && _nameProvider() is { } current)
            {
                Volatile.Write(ref field, current);
                return current;
            }

            return Volatile.Read(ref field);
        }
        private init;
    }
}
