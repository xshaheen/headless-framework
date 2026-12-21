// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.ComponentModel;
using Headless.UnitOfWork;

namespace Headless.Tabular;

/// <summary>
/// Plumbing behind <c>unit.Tabular</c>: the enlisted checkpointing feature registered by <c>AddHeadlessTabular</c>
/// and resolved through <see cref="IUnitOfWork.GetFeature{TFeature}" />.
/// </summary>
[PublicAPI]
[EditorBrowsable(EditorBrowsableState.Never)]
public interface IUnitOfWorkTabular : IUnitOfWorkFeature
{
    /// <summary>
    /// Records a chunk checkpoint, advances progress outcome counts, and renews the import run's fenced lease inside
    /// <paramref name="unitOfWork" />'s active transaction.
    /// </summary>
    ValueTask RecordChunkCheckpointAsync(
        IUnitOfWork unitOfWork,
        TabularImportCheckpoint checkpoint,
        CancellationToken cancellationToken = default
    );
}

/// <summary>Unit-of-work receiver exposed by <c>unit.Tabular</c> for atomic tabular import checkpoints.</summary>
[PublicAPI]
public sealed class UnitOfWorkTabular
{
    private readonly IUnitOfWork _unitOfWork;
    private readonly IUnitOfWorkTabular _feature;

    internal UnitOfWorkTabular(IUnitOfWork unitOfWork, IUnitOfWorkTabular feature)
    {
        _unitOfWork = unitOfWork;
        _feature = feature;
    }

    /// <summary>
    /// Enlists <paramref name="checkpoint" /> in this unit of work's transaction so domain writes and the import
    /// checkpoint commit or roll back atomically.
    /// </summary>
    public ValueTask RecordChunkCheckpointAsync(
        TabularImportCheckpoint checkpoint,
        CancellationToken cancellationToken = default
    ) => _feature.RecordChunkCheckpointAsync(_unitOfWork, checkpoint, cancellationToken);
}
