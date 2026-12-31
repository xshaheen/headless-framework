// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.UnitOfWork.Internal;

/// <summary>
/// Applies transactional unit-local state (such as in-memory staged rows and row locks) once the unit commits, before
/// <c>OnCompleted</c> callbacks run, matching relational providers where the commit writes the rows and releases their
/// locks before the completion drain starts.
/// </summary>
/// <remarks>
/// Applying from an <c>OnCompleted</c> callback instead would make the outcome depend on registration order: a callback
/// registered earlier runs while the locks are still held, and waits forever on any of them.
/// </remarks>
internal interface IUnitOfWorkCommitApply
{
    void ApplyBeforeCompletionDrain();
}
