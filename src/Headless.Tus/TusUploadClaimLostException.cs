// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Headless.Tus;

/// <summary>
/// Thrown when a consumer no longer holds the upload it was given: its claim ended and another consumer, a cleanup
/// pass, or the application's own delete may have taken the upload. The consumer's callback ran, at least in part, so
/// its external effects may exist, and the upload may be consumed again.
/// </summary>
/// <param name="fileId">The upload's file id.</param>
/// <param name="innerException">What the consumer's callback threw, if it threw.</param>
/// <exception cref="ArgumentNullException"><paramref name="fileId"/> is <see langword="null"/>.</exception>
[PublicAPI]
public sealed class TusUploadClaimLostException(string fileId, Exception? innerException = null)
    : InvalidOperationException(
        $"The claim on upload '{Argument.IsNotNull(fileId)}' was lost before its consumer finished. Another "
            + "consumer may process the upload again.",
        innerException
    )
{
    /// <summary>The upload's file id.</summary>
    public string FileId { get; } = fileId;
}
