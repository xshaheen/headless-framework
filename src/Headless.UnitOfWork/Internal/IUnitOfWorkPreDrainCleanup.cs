// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.UnitOfWork.Internal;

/// <summary>
/// Releases resource-associated state (such as adopted sibling context transaction wrappers) before
/// <c>OnCompleted</c> or <c>OnFailed</c> callbacks drain.
/// </summary>
internal interface IUnitOfWorkPreDrainCleanup
{
    void ReleaseBeforeDrain();
}
