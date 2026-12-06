// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Tus;

/// <summary>Why an upload endpoint or the expired-uploads cleanup is removing an upload.</summary>
[PublicAPI]
public enum TusUploadRemovalReason
{
    /// <summary>The upload's client terminated it before it was finished (<c>DELETE</c>).</summary>
    ClientDeleted = 0,

    /// <summary>The upload was not finished within its endpoint's <see cref="TusUploadEndpointOptions.Expiration"/>.</summary>
    Expired = 1,

    /// <summary>The endpoint refused the upload's content, for example bytes that are not an allowed file format.</summary>
    Refused = 2,

    /// <summary>
    /// The upload was finished, and the application did not keep or delete it within its endpoint's
    /// <see cref="TusUploadEndpointOptions.FinishedUploadRetention"/>.
    /// </summary>
    RetentionExpired = 3,
}
