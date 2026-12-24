// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Tus;

/// <summary>The tus operation a request asks an upload endpoint to perform.</summary>
[PublicAPI]
public enum TusUploadOperation
{
    /// <summary>Creates a new upload (<c>POST</c>).</summary>
    Create = 0,

    /// <summary>Reads an upload's offset, length, and metadata (<c>HEAD</c>).</summary>
    ReadStatus = 1,

    /// <summary>Appends bytes to an upload (<c>PATCH</c>).</summary>
    Write = 2,

    /// <summary>Terminates an incomplete upload (<c>DELETE</c>).</summary>
    Delete = 3,
}
