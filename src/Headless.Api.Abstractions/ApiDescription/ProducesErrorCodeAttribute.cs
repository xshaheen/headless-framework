// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Headless.Api;

/// <summary>
/// Declares an HTTP problem status and error code (<c>error.code</c> of the problem-details body) that an endpoint can
/// answer.
/// </summary>
/// <remarks>
/// <para>
/// Headless.OpenApi documents <see cref="StatusCode"/> as a problem-details response when the operation does not already
/// list it, and records <c>{ "status": StatusCode, "code": Code }</c> in the operation's
/// <c>x-headless-problem-codes</c> extension beside the codes the framework's own features answer (preconditions,
/// idempotency). A generated client can then branch on the code without copying the string. Nothing enforces the
/// declaration at run time.
/// </para>
/// <para>
/// Apply it to an MVC action or controller, or add it to a Minimal API endpoint or route group with
/// <c>ProducesErrorCode(...)</c>. Repeat it once per status/code pair. The declarations are endpoint metadata, so a test
/// can read an endpoint's declared set without generating a document:
/// <c>endpoint.Metadata.GetOrderedMetadata&lt;ProducesErrorCodeAttribute&gt;()</c>.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// [HttpPost]
/// [ProducesErrorCode(StatusCodes.Status409Conflict, OrderErrors.Codes.AlreadyCancelled)]
/// public IActionResult Cancel(Guid id) => Ok();
/// </code>
/// </example>
/// <param name="statusCode">The HTTP error status code (400 to 599) of the response that carries <paramref name="code"/>.</param>
/// <param name="code">The machine-readable error code, such as <c>OrderErrors.Codes.AlreadyCancelled</c>.</param>
/// <exception cref="ArgumentOutOfRangeException"><paramref name="statusCode"/> is not between 400 and 599.</exception>
/// <exception cref="ArgumentException"><paramref name="code"/> is <see langword="null"/>, empty, or white space.</exception>
[PublicAPI]
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, AllowMultiple = true, Inherited = false)]
public sealed class ProducesErrorCodeAttribute(int statusCode, string code) : Attribute
{
    /// <summary>The HTTP problem response status code (400 to 599).</summary>
    public int StatusCode { get; } = Argument.IsInclusiveBetween(statusCode, 400, 599);

    /// <summary>The machine-readable error code carried by the response.</summary>
    public string Code { get; } = Argument.IsNotNullOrWhiteSpace(code);
}
