// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Headless.Api;

/// <summary>
/// Declares an error code (<c>error.code</c> of the problem-details body) the endpoint can answer, with the status of
/// that response.
/// </summary>
/// <remarks>
/// <para>
/// Headless.OpenApi documents the status as a problem-details response, and lists the code with it in the operation's
/// <c>x-headless-problem-codes</c> extension, beside the codes the framework's own features answer (preconditions,
/// idempotency). A generated client can then branch on the code without copying the string. Nothing enforces the
/// declaration at run time.
/// </para>
/// <para>
/// Apply it to an MVC action or controller, or add it to a Minimal API endpoint with <c>ProducesErrorCode(...)</c>. Repeat
/// it once per code. Declare only codes the endpoint's own handler or services answer: a code you do not declare is
/// never guessed.
/// </para>
/// </remarks>
[PublicAPI]
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, AllowMultiple = true, Inherited = false)]
public sealed class ProducesErrorCodeAttribute : Attribute
{
    /// <summary>Initializes the declaration.</summary>
    /// <param name="code">The error code, such as <c>orders:out_of_stock</c>. Must not be empty or white space.</param>
    /// <param name="statusCode">The status of the response that carries the code, from 400 to 599.</param>
    /// <exception cref="ArgumentNullException"><paramref name="code"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="code"/> is empty or white space.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="statusCode"/> is outside 400 to 599.</exception>
    public ProducesErrorCodeAttribute(string code, int statusCode)
    {
        Code = Argument.IsNotNullOrWhiteSpace(code);
        StatusCode = Argument.IsInclusiveBetween(statusCode, 400, 599);
    }

    /// <summary>The error code.</summary>
    public string Code { get; }

    /// <summary>The status of the response that carries the code.</summary>
    public int StatusCode { get; }
}
