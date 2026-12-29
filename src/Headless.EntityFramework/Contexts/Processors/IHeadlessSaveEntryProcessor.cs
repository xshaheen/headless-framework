// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace Headless.EntityFramework;

/// <summary>
/// Stage in the ordered processor chain run by <see cref="HeadlessSaveChangesPipeline"/> against every
/// tracked entry before <c>SaveChanges</c> dispatches to the database.
/// </summary>
/// <remarks>
/// Processors execute in registration order during the initial pass and again during domain-event
/// recollection whenever a tracked entity enters a mutating state (<c>Added</c>, <c>Modified</c>, or
/// <c>Deleted</c>) not yet processed in that <c>SaveChanges</c> call (never again when an already-processed
/// <c>Modified</c> entity stays <c>Modified</c>). Stamp audit fields, generate IDs, or enqueue messages on
/// the <see cref="HeadlessSaveEntryContext"/> — do not call <c>context.DbContext.SaveChanges</c> from within
/// a processor.
/// </remarks>
public interface IHeadlessSaveEntryProcessor
{
    /// <summary>
    /// Processes a single tracked entity entry for the current save round.
    /// </summary>
    /// <param name="entry">The tracked entity entry to inspect or mutate.</param>
    /// <param name="context">The per-save scratchpad shared across all processors for this round.</param>
    void Process(EntityEntry entry, HeadlessSaveEntryContext context);
}
