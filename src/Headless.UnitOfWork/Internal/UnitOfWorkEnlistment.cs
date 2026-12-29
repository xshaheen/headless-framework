// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.UnitOfWork;

/// <summary>Unit-of-work state checks that run before an enlisted call short-circuits an empty batch.</summary>
internal static class UnitOfWorkEnlistment
{
    public static void RequireActive(IUnitOfWork unitOfWork, string operation)
    {
        if (unitOfWork.State != UnitOfWorkState.Active)
        {
            throw new InvalidOperationException(
                $"The unit of work is {unitOfWork.State}; an {operation} needs a live transaction to join."
            );
        }

        if (unitOfWork.Resource is IRelationalUnitOfWorkResource { IsTransactionCompleted: true })
        {
            throw new InvalidOperationException(
                $"The unit of work's transaction already completed; an {operation} cannot join it."
            );
        }
    }
}
