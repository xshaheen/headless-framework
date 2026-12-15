// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Threading;

namespace Headless.Context;

/// <summary>
/// <see cref="ICurrentStampActor"/> that falls back to the user and account ids of <see cref="ICurrentUser"/> outside
/// every <see cref="Change"/> scope.
/// </summary>
/// <remarks>
/// The override slot is process-wide, so a scope opened through one instance is seen through every other instance,
/// whichever container resolved it.
/// </remarks>
[PublicAPI]
public sealed class CurrentStampActor(ICurrentUser currentUser) : ICurrentStampActor
{
    private static readonly AmbientValue<StampActor?> _Override = new();

    /// <inheritdoc/>
    public StampActor Actor => _Override.Current ?? new StampActor(currentUser.UserId, currentUser.AccountId);

    /// <inheritdoc/>
    public StampActor? Override => _Override.Current;

    /// <inheritdoc/>
    [MustDisposeResource]
    public IDisposable Change(StampActor actor)
    {
        return _Override.Push(actor);
    }
}
