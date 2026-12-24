// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Headless.Jobs;

/// <summary>
/// Raised when a single job execution attempt exceeds its configured execution timeout.
/// </summary>
/// <remarks>
/// Failure policies can match this exception directly, for example <c>FailOn&lt;JobTimeoutException&gt;()</c> to end
/// a timed-out job immediately as <see cref="JobStatus.Failed"/> without retrying. Because this type derives from
/// <see cref="TimeoutException"/>, rules matching <see cref="TimeoutException"/> also match it.
/// </remarks>
[PublicAPI]
public sealed class JobTimeoutException : TimeoutException
{
    /// <summary>Initializes a new instance for the timed-out job <paramref name="functionName"/>.</summary>
    /// <param name="functionName">The durable identity of the job function that timed out.</param>
    /// <param name="timeout">The configured execution timeout that elapsed.</param>
    public JobTimeoutException(string functionName, TimeSpan timeout)
        : this(functionName, timeout, innerException: null) { }

    /// <summary>
    /// Initializes a new instance for the timed-out job <paramref name="functionName"/> with an optional
    /// <paramref name="innerException"/> (such as the <see cref="OperationCanceledException"/> thrown by a cooperative
    /// handler after timeout cancellation).
    /// </summary>
    /// <param name="functionName">The durable identity of the job function that timed out.</param>
    /// <param name="timeout">The configured execution timeout that elapsed.</param>
    /// <param name="innerException">The underlying cancellation or fault, if any.</param>
    public JobTimeoutException(string functionName, TimeSpan timeout, Exception? innerException)
        : base(_FormatMessage(Argument.IsNotNullOrWhiteSpace(functionName), timeout), innerException)
    {
        FunctionName = functionName;
        Timeout = timeout;
    }

    /// <summary>Initializes a new instance with a custom failure message.</summary>
    /// <param name="message">The failure message.</param>
    public JobTimeoutException(string message)
        : base(message) { }

    /// <summary>Initializes a new instance with a custom failure message and inner exception.</summary>
    /// <param name="message">The failure message.</param>
    /// <param name="innerException">The underlying cause.</param>
    public JobTimeoutException(string message, Exception? innerException)
        : base(message, innerException) { }

    /// <summary>The durable identity of the job function that timed out, when known.</summary>
    public string? FunctionName { get; }

    /// <summary>The configured execution timeout that elapsed, or <see cref="TimeSpan.Zero"/> when not specified.</summary>
    public TimeSpan Timeout { get; }

    private static string _FormatMessage(string functionName, TimeSpan timeout) =>
        $"Job '{functionName}' exceeded its execution timeout of {timeout}.";
}
