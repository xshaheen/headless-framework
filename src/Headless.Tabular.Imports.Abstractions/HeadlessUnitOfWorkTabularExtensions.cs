// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Tabular;

namespace Headless.UnitOfWork;

/// <summary>Adds the <c>unit.Tabular</c> enlisted checkpointing accessor to <see cref="IUnitOfWork" />.</summary>
public static class HeadlessUnitOfWorkTabularExtensions
{
    extension(IUnitOfWork unitOfWork)
    {
        /// <summary>
        /// Gets the tabular import checkpoint receiver bound to <paramref name="unitOfWork" />. Every write through
        /// this receiver enlists in the unit's transaction.
        /// </summary>
        /// <exception cref="InvalidOperationException">
        /// <c>AddHeadlessTabularImports</c> with a storage provider was not called during startup, or the unit is no longer
        /// active.
        /// </exception>
        public UnitOfWorkTabular Tabular
        {
            get
            {
                Argument.IsNotNull(unitOfWork);

                if (unitOfWork.State != UnitOfWorkState.Active)
                {
                    throw new InvalidOperationException(
                        $"The unit of work is {unitOfWork.State}; tabular import checkpointing requires an active unit."
                    );
                }

                var feature = unitOfWork.GetFeature<IUnitOfWorkTabular>()
                    ?? throw new InvalidOperationException(
                        "No tabular import storage is registered for this unit of work. Call AddHeadlessTabularImports during startup with UseInMemory, UsePostgreSql, or UseSqlServer."
                    );

                return new UnitOfWorkTabular(unitOfWork, feature);
            }
        }
    }
}
