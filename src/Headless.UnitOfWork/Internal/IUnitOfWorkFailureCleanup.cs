// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.UnitOfWork.Internal;

/// <summary>
/// Releases transactional unit-local state (such as in-memory row locks) before <c>OnFailed</c> callbacks run,
/// matching relational providers where rollback releases row locks before the failure drain starts.
/// </summary>
internal interface IUnitOfWorkFailureCleanup
{
    void ReleaseBeforeFailureDrain();
}
