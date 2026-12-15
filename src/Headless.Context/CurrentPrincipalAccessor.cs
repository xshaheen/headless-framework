// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Security.Claims;
using Headless.Threading;

namespace Headless.Context;

/// <summary>
/// Base class for <see cref="ICurrentPrincipalAccessor"/> implementations that layer an
/// <see cref="AmbientValue{T}"/> override slot on top of an implementation-defined fallback
/// principal, such as <see cref="Thread.CurrentPrincipal"/>.
/// </summary>
/// <remarks>
/// The ambient slot stores only the explicitly overridden principal. When no override is open, or the innermost
/// override is <see langword="null"/>, <see cref="Principal"/> delegates to <see cref="GetClaimsPrincipal"/>.
/// Disposing a scope closes it in every flow that inherited it, so a task that outlives the scope falls back to the
/// principal the enclosing scope set.
/// </remarks>
public abstract class CurrentPrincipalAccessor : ICurrentPrincipalAccessor
{
    private readonly AmbientValue<ClaimsPrincipal> _currentPrincipal = new();

    /// <inheritdoc/>
    public ClaimsPrincipal? Principal => _currentPrincipal.Current ?? GetClaimsPrincipal();

    /// <summary>
    /// Returns the fallback principal when no explicit override is active in the current
    /// async context. Derived classes resolve the principal from their specific source,
    /// such as <see cref="Thread.CurrentPrincipal"/> or an HTTP context.
    /// </summary>
    /// <returns>The fallback <see cref="ClaimsPrincipal"/>, or <see langword="null"/>.</returns>
    protected abstract ClaimsPrincipal? GetClaimsPrincipal();

    /// <inheritdoc/>
    [MustDisposeResource]
    public virtual IDisposable Change(ClaimsPrincipal? principal)
    {
        return _currentPrincipal.Push(principal);
    }
}

/// <summary>
/// <see cref="CurrentPrincipalAccessor"/> implementation that uses <see cref="Thread.CurrentPrincipal"/>
/// as the fallback when no async-local override is active.
/// </summary>
/// <remarks>
/// Suitable for non-ASP.NET hosted environments, such as console apps and worker services,
/// that rely on the thread-static principal.
/// </remarks>
public class ThreadCurrentPrincipalAccessor : CurrentPrincipalAccessor
{
    /// <inheritdoc/>
    protected override ClaimsPrincipal? GetClaimsPrincipal()
    {
        return Thread.CurrentPrincipal as ClaimsPrincipal;
    }
}
