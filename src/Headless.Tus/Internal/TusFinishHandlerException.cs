// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Tus.Internal;

/// <summary>
/// A finish handler failed after the upload's bytes were stored. It leaves tusdotnet before tusdotnet writes its
/// answer, so the endpoint answers the request itself, as tus clients expect a server error to look.
/// </summary>
#pragma warning disable CA1064 // False positive: the endpoint catches it, so no application code ever sees the type.
internal sealed class TusFinishHandlerException(Exception innerException)
    : Exception("A finish handler failed after the upload was stored.", innerException);
#pragma warning restore CA1064
