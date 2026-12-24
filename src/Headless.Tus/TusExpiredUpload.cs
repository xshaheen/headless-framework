// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Tus;

/// <summary>
/// An upload an <see cref="ITusUploadLifecycleStore"/> found due for removal, as it hands it over before deleting
/// it.
/// </summary>
[PublicAPI]
public sealed class TusExpiredUpload
{
    /// <summary>The upload's file id.</summary>
    public required string FileId { get; init; }

    /// <summary>
    /// The upload's <c>Upload-Metadata</c> value exactly as the store was given it when the upload was created, or
    /// <see langword="null"/> when it was created with none.
    /// </summary>
    public required string? Metadata { get; init; }

    /// <summary>
    /// <see langword="true"/> for a finished upload whose removal deadline passed, <see langword="false"/> for an
    /// unfinished upload that expired.
    /// </summary>
    public bool IsFinished { get; init; }
}
