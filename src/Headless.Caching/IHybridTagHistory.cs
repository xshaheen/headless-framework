// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Caching;

internal interface IHybridTagHistory
{
    void SetDurableMarkerReader(IDurableTagMarkerReader? reader);

    void TrackPublication(bool starting);

    /// <summary>
    /// Wipes local L1 entries and tag markers while advancing <c>FlushGenerationTicks</c> only up to
    /// <paramref name="flushBarrier"/> (or leaving existing barriers unchanged when <see langword="null"/>, for a
    /// backplane subscription-gap wipe where L2 still holds valid entries written earlier).
    /// </summary>
    ValueTask FlushLocalEntriesAsync(DateTimeOffset? flushBarrier, CancellationToken cancellationToken);
}
