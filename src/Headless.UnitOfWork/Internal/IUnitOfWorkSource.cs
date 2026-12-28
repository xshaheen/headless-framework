// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.UnitOfWork.Internal;

/// <summary>
/// Where a <c>RunAsync</c> call finds or begins its unit: the only part of the run that differs per provider. A provider
/// implements it as a struct, so <see cref="UnitOfWorkRunner" /> passes it down without a delegate or a closure.
/// </summary>
internal interface IUnitOfWorkSource
{
    /// <summary>
    /// The live unit already bound to the resource, or <see langword="null" /> to begin one. The runner awaits it before
    /// anything else, so a stale unit the lookup abandons has released its transaction and connection before the begin
    /// runs. A provider that must refuse a begin on this resource throws from here, so the refusal surfaces before the
    /// strategy and never replays.
    /// </summary>
    ValueTask<IUnitOfWork?> FindJoinedAsync(UnitOfWorkScopeOption scopeOption);

    /// <summary>Begins a fresh owned unit for one attempt and binds it to the resource.</summary>
    ValueTask<IUnitOfWork> BeginAsync(CancellationToken cancellationToken);
}
