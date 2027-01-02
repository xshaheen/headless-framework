// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Blobs;

/// <summary>What happened to one entry of a bulk operation.</summary>
public enum BlobBulkOutcome
{
    /// <summary>The blob was uploaded or deleted.</summary>
    Succeeded = 1,

    /// <summary>The blob to delete does not exist. A bulk upload never reports it.</summary>
    NotFound = 2,

    /// <summary>The entry failed; <see cref="BlobBulkResult.Exception"/> holds the cause.</summary>
    Failed = 3,
}
