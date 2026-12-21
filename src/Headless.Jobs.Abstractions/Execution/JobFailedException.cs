// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Jobs;

/// <summary>
/// Thrown by <see cref="JobContext.Fail(string)"/> to end the current job attempt immediately as
/// <see cref="JobStatus.Failed"/> without consulting retry predicates.
/// </summary>
[PublicAPI]
public sealed class JobFailedException : Exception
{
    /// <summary>Initializes a new instance with the intentional failure <paramref name="reason"/>.</summary>
    /// <param name="reason">Non-blank failure reason recorded on the job and attempt.</param>
    public JobFailedException(string reason)
        : base(reason) { }

    /// <summary>Initializes a new instance with the intentional failure <paramref name="reason"/> and inner exception.</summary>
    /// <param name="reason">Non-blank failure reason recorded on the job and attempt.</param>
    /// <param name="innerException">The underlying cause.</param>
    public JobFailedException(string reason, Exception? innerException)
        : base(reason, innerException) { }
}
