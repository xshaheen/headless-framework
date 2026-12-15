// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.UnitOfWork;

/// <summary>Controls whether <c>RunAsync</c> can use a unit already bound to the context or connection.</summary>
[PublicAPI]
public enum UnitOfWorkScopeOption
{
    /// <summary>Join the active unit if present. Otherwise begin and own a new unit.</summary>
    JoinIfActive = 0,

    /// <summary>
    /// Require ownership. Throw <see cref="InvalidOperationException" /> before running the block if a unit
    /// is active on the resource. Use a separate connection to run an independent transaction alongside it.
    /// </summary>
    RejectAmbient = 1,
}
