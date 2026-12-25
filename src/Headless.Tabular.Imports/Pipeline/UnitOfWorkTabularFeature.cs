// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Tabular.Storage;
using Headless.UnitOfWork;

namespace Headless.Tabular.Pipeline;

/// <summary>Enlists tabular import chunk checkpoints into the caller's active <see cref="IUnitOfWork" />.</summary>
internal sealed class UnitOfWorkTabularFeature(ITabularImportStore store, TabularRequestResolver resolver)
    : IUnitOfWorkTabular
{
    private const string _ReplayPreventedReason =
        "A tabular import checkpoint write joined a unit of work observed by an outer save pipeline. Open the unit with BeginAsync or RunAsync to keep replayable chunk commits.";

    public async ValueTask RecordChunkCheckpointAsync(
        IUnitOfWork unitOfWork,
        TabularImportCheckpoint checkpoint,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(unitOfWork);
        Argument.IsNotNull(checkpoint);

        if (unitOfWork.State != UnitOfWorkState.Active)
        {
            throw new InvalidOperationException(
                $"The unit of work is {unitOfWork.State}; tabular import checkpointing requires an active unit."
            );
        }

        store.ValidateEnlistment(unitOfWork);

        if (unitOfWork.Resource is { IsOwned: false })
        {
            unitOfWork.PreventRetry(_ReplayPreventedReason);
        }

        await store
            .RecordChunkCheckpointAsync(
                unitOfWork,
                checkpoint,
                resolver.CurrentOptions.ConfirmLeaseDuration,
                cancellationToken
            )
            .ConfigureAwait(false);

        // Tells the chunk that owns the checkpoint, so the pipeline does not write it a second time.
        checkpoint.Recorded?.Invoke();
    }
}
