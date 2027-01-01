// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Headless.Api;

/// <summary>
/// Declares an error code (<c>error.code</c> of the problem-details body) that an endpoint can answer, and the HTTP
/// status it answers with.
/// </summary>
/// <remarks>
/// <para>
/// Leave the status out for a code of an error catalog. The kind the catalog states gives it:
/// <c>errors.conflict.already_cancelled</c> answers 409. Name the status for a code no catalog has, or for one the
/// application answers with another status.
/// </para>
/// <para>
/// Headless.OpenApi documents the status as a problem-details response when the operation does not already list it, and
/// records <c>{ "status": ..., "code": ... }</c> in the operation's <c>x-headless-problem-codes</c> extension beside the
/// codes the framework's own features answer (preconditions, idempotency). A generated client can then branch on the
/// code without copying the string. Nothing enforces the declaration at run time.
/// </para>
/// <para>
/// Apply it to an MVC action or controller, or add it to a Minimal API endpoint or route group with
/// <c>ProducesErrorCodes(...)</c> or <c>ProducesErrorCode(...)</c>. Repeat it once per code. The declarations are
/// endpoint metadata, so a test can read an endpoint's declared set without generating a document:
/// <c>endpoint.Metadata.GetOrderedMetadata&lt;ProducesErrorCodeAttribute&gt;()</c>.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// [HttpPost]
/// [ProducesErrorCode(OrderErrors.Codes.AlreadyCancelled)]
/// public IActionResult Cancel(Guid id) => Ok();
/// </code>
/// </example>
/// <param name="code">
/// The machine-readable error code of a catalog, such as <c>OrderErrors.Codes.AlreadyCancelled</c>, which answers with
/// the status of its kind.
/// </param>
/// <exception cref="ArgumentException"><paramref name="code"/> is <see langword="null"/>, empty, or white space.</exception>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, AllowMultiple = true, Inherited = false)]
public sealed class ProducesErrorCodeAttribute(string code) : Attribute
{
    /// <summary>Declares a code and the status of the response that carries it.</summary>
    /// <param name="statusCode">The HTTP error status code (400 to 599) of the response that carries <paramref name="code"/>.</param>
    /// <param name="code">The machine-readable error code, such as <c>OrderErrors.Codes.AlreadyCancelled</c>.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="statusCode"/> is not between 400 and 599.</exception>
    /// <exception cref="ArgumentException"><paramref name="code"/> is <see langword="null"/>, empty, or white space.</exception>
    public ProducesErrorCodeAttribute(int statusCode, string code)
        : this(code)
    {
        StatusCode = Argument.IsInclusiveBetween(statusCode, 400, 599);
    }

    /// <summary>
    /// The HTTP problem response status code (400 to 599), or <see langword="null"/> for the status of the kind the error
    /// catalog gives <see cref="Code"/>.
    /// </summary>
    public int? StatusCode { get; }

    /// <summary>The machine-readable error code carried by the response.</summary>
    public string Code { get; } = Argument.IsNotNullOrWhiteSpace(code);
}
