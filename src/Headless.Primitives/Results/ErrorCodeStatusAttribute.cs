// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Headless.Primitives;

/// <summary>
/// Declares the HTTP statuses of the problem-details responses that carry an error code, on the
/// <c>public const string</c> field of an <c>*ErrorCodes</c> class that holds the code.
/// </summary>
/// <remarks>
/// <para>
/// The framework publishes its wire contract, every error code with its statuses and every header name, from these
/// attributes, so a client generated from that contract can branch on a code without copying the string. List every
/// status the framework can answer with the code: <c>g:idempotency_key_reused</c> answers 409 or 422. A status an application
/// chooses itself, through <c>HeadlessProblemDetailsOptions.MapError</c> or its own exception, is not listed.
/// </para>
/// <para>
/// Set <see cref="IsFieldError"/> on a validation code that travels inside the <c>errors</c> map of a 422 response,
/// keyed by the field it describes, rather than as the response's own <c>error.code</c>.
/// </para>
/// </remarks>
[PublicAPI]
[AttributeUsage(AttributeTargets.Field, AllowMultiple = false, Inherited = false)]
public sealed class ErrorCodeStatusAttribute : Attribute
{
    /// <summary>Initializes the attribute with the statuses of the responses that carry the code.</summary>
    /// <param name="status">The status a response carrying the code has.</param>
    /// <param name="additionalStatuses">Other statuses a response carrying the code can have.</param>
    /// <exception cref="ArgumentOutOfRangeException">A status is not between 100 and 599.</exception>
    public ErrorCodeStatusAttribute(int status, params int[] additionalStatuses)
    {
        Argument.IsNotNull(additionalStatuses);

        int[] statuses = [status, .. additionalStatuses];

        foreach (var value in statuses)
        {
            Argument.IsInclusiveBetween(value, 100, 599);
        }

        Status = status;
        AdditionalStatuses = additionalStatuses;
        Statuses = statuses;
    }

    /// <summary>The status a response carrying the code has.</summary>
    public int Status { get; }

    /// <summary>Other statuses a response carrying the code can have.</summary>
    public IReadOnlyList<int> AdditionalStatuses { get; }

    /// <summary>Every status a response carrying the code can have: <see cref="Status"/> first, then the others.</summary>
    public IReadOnlyList<int> Statuses { get; }

    /// <summary>
    /// Whether the code describes one field inside the <c>errors</c> map of a 422 validation response rather than the
    /// response as a whole.
    /// </summary>
    public bool IsFieldError { get; set; }
}
