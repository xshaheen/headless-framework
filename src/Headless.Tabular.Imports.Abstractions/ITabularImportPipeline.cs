// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.UnitOfWork;

namespace Headless.Tabular;

/// <summary>
/// Framework-owned preview-then-confirm tabular import pipeline over Blobs staging, explicit <see cref="IUnitOfWork" />,
/// fenced row leases, and Jobs or Messaging outbox confirm execution.
/// </summary>
public interface ITabularImportPipeline
{
    /// <summary>Computes the upload's SHA-256 digest, persists a staged import run, and streams the bytes into blob storage.</summary>
    ValueTask<TabularImportRun> StageAsync(
        TabularImportStageRequest request,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Runs a validate-only preview over the staged blob, classifying rows into <c>New</c>, <c>Update</c>, <c>Skip</c>,
    /// or <c>Invalid</c> and recording summary counts without writing domain data.
    /// </summary>
    ValueTask<TabularImportPreview> PreviewAsync(
        string importId,
        TabularImportPreviewRequest? request = null,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Confirms a previewed import run after verifying its SHA-256 digest and expiry. Repeating confirmation with the
    /// same digest is idempotent: while the run is still <see cref="TabularImportStatus.Confirming" />, a repeated call
    /// re-dispatches using the run's stored confirm mode (enqueuing a fresh confirm job if a prior confirm job reached a
    /// terminal state, or continuing inline execution if no lease is held), so callers can retry after a dispatch or job
    /// failure without a unit of work.
    /// </summary>
    ValueTask<TabularImportConfirmResult> ConfirmAsync(
        string importId,
        TabularImportConfirmRequest request,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Confirms a previewed import run inside <paramref name="unitOfWork" />, enlisting the ledger state transition and
    /// <c>unit.Jobs</c> or <c>unit.Outbox</c> dispatch in the caller's transaction.
    /// </summary>
    ValueTask<TabularImportConfirmResult> ConfirmAsync(
        IUnitOfWork unitOfWork,
        string importId,
        TabularImportConfirmRequest request,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Executes chunked commits for a confirmed run under a fenced lease, resuming after <c>LastCommittedRow</c> so a
    /// crashed worker resumes at the next uncommitted chunk with zero duplicate rows.
    /// </summary>
    ValueTask<TabularImportRun> ExecuteConfirmAsync(string importId, CancellationToken cancellationToken = default);

    /// <summary>Cancels a staged or previewed import run before confirmation.</summary>
    ValueTask<bool> CancelAsync(string importId, CancellationToken cancellationToken = default);
}
