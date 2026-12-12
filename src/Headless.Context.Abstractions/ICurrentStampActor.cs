// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Context;

/// <summary>
/// Resolves the actor a save records in audit actor ids, and overrides it for a scope without changing
/// <see cref="ICurrentUser"/>.
/// </summary>
/// <remarks>
/// <para>
/// Use <see cref="Change"/> when the rows an operation writes must not be attributed to the signed-in user, such as a
/// bulk import that runs inside a request: <see cref="StampActor.None"/> records no actor, and a
/// <see cref="StampActor"/> with a service account's id attributes the rows to that account. The audit log,
/// authorization, and tenant checks still see the signed-in user.
/// </para>
/// <para>
/// The override flows with the async execution context: a unit of work, a mediator send, or a save on another
/// context started inside the scope sees it. It does not travel with an integration message or a job, which stamp
/// under their own context. A nested <see cref="Change"/> replaces the outer override until it is disposed.
/// </para>
/// </remarks>
[PublicAPI]
public interface ICurrentStampActor
{
    /// <summary>
    /// Gets the actor of the innermost open <see cref="Change"/> scope, or, outside every scope, the user and account
    /// ids of <see cref="ICurrentUser"/>.
    /// </summary>
    StampActor Actor { get; }

    /// <summary>
    /// Gets the actor of the innermost open <see cref="Change"/> scope, or <see langword="null"/> outside every scope,
    /// where <see cref="Actor"/> falls back to <see cref="ICurrentUser"/>.
    /// </summary>
    /// <remarks>
    /// A save reads this instead of <see cref="Actor"/> so it can share one read of <see cref="ICurrentUser"/> with the
    /// audit log, whose actor is always the signed-in user.
    /// </remarks>
    StampActor? Override { get; }

    /// <summary>Makes <paramref name="actor"/> the recorded actor until the returned handle is disposed.</summary>
    /// <param name="actor">
    /// The actor to record. The override is total: an entity whose actor ids are <see cref="Primitives.AccountId"/> records
    /// <see cref="StampActor.AccountId"/> even when it is <see langword="null"/>, never the signed-in user's id.
    /// </param>
    /// <returns>
    /// A handle that ends the scope. Disposing it also ends the scope in every task the scope started.
    /// </returns>
    [MustDisposeResource]
    IDisposable Change(StampActor actor);
}
