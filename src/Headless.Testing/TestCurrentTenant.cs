// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.MultiTenancy;
using Headless.Threading;

namespace Headless.Testing;

/// <summary>
/// Mutable <see cref="ICurrentTenant"/> implementation for tests. Allows direct assignment of
/// <see cref="Id"/> and <see cref="Name"/> as defaults, and async-local scoped changes via <see cref="Change"/>
/// matching production <c>CurrentTenant</c> semantics.
/// </summary>
public sealed class TestCurrentTenant : ICurrentTenant
{
    private readonly AmbientValue<TenantScope> _ambient = new();

    /// <summary><see langword="true"/> when <see cref="Id"/> is non-null.</summary>
    public bool IsAvailable => Id is not null;

    /// <summary>
    /// The current tenant identifier, or <see langword="null"/> when no tenant is active.
    /// Reads the active <see cref="Change"/> scope in the current async execution context when one is open; otherwise
    /// returns the directly assigned default value.
    /// </summary>
    public string? Id
    {
        get => _ambient.Current is { } scope ? scope.Id : field;
        set;
    }

    /// <summary>
    /// The current tenant display name, or <see langword="null"/> when no tenant is active.
    /// Reads the active <see cref="Change"/> scope in the current async execution context when one is open; otherwise
    /// returns the directly assigned default value.
    /// </summary>
    public string? Name
    {
        get => _ambient.Current is { } scope ? scope.Name : field;
        set;
    }

    /// <summary>
    /// Temporarily changes the active tenant in the current async execution flow to <paramref name="id"/> /
    /// <paramref name="name"/> and returns an idempotent, order-safe handle that closes the scope when disposed.
    /// </summary>
    /// <param name="id">The tenant identifier to activate for the duration of the scope.</param>
    /// <param name="name">The tenant display name. Defaults to <see langword="null"/>.</param>
    /// <returns>
    /// An <see cref="IDisposable"/> that closes this scope in this flow and any flow that inherited it.
    /// </returns>
    public IDisposable Change(string? id, string? name = null)
    {
        return _ambient.Push(new TenantScope(id, name));
    }

    private sealed record TenantScope(string? Id, string? Name);
}
