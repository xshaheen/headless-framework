// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using Headless.Checks;
using Headless.Primitives;

namespace Headless.Api;

/// <summary>
/// Declares an error code (<c>error.code</c> of the problem-details body) the endpoint can answer, by the
/// <c>public const string</c> that holds it in an <c>*ErrorCodes</c> class. The statuses come from that constant's
/// <see cref="ErrorCodeStatusAttribute"/>, so the declaration never restates them.
/// </summary>
/// <remarks>
/// <para>
/// Headless.OpenApi documents each status as a problem-details response, and lists the code with each status in the
/// operation's <c>x-headless-problem-codes</c> extension, beside the codes the framework's own features answer
/// (preconditions, idempotency). A generated client can then branch on the code without copying the string. Nothing
/// enforces the declaration at run time.
/// </para>
/// <para>
/// Apply it to an MVC action or controller, or add it to a Minimal API endpoint or route group with
/// <c>ProducesErrorCode(...)</c>. Repeat it once per code. Declare only codes the endpoint's own handler or services
/// answer: a code you do not declare is never guessed. The declarations are endpoint metadata, so a test can read an
/// endpoint's declared set without generating a document:
/// <c>endpoint.Metadata.GetOrderedMetadata&lt;ProducesErrorCodeAttribute&gt;()</c>.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// public static class OrderErrorCodes
/// {
///     [ErrorCodeStatus(409)]
///     public const string OutOfStock = "orders:out_of_stock";
/// }
///
/// [HttpPost]
/// [ProducesErrorCode(typeof(OrderErrorCodes), OrderErrorCodes.OutOfStock)]
/// public IActionResult Create(CreateOrderRequest request) => Ok();
/// </code>
/// </example>
/// <param name="errorCodes">
/// The <c>*ErrorCodes</c> class, such as <c>typeof(OrderErrorCodes)</c>, that declares the code as a
/// <c>public const string</c> marked <see cref="ErrorCodeStatusAttribute"/>.
/// </param>
/// <param name="code">The code, passed as the constant itself, such as <c>OrderErrorCodes.OutOfStock</c>.</param>
/// <exception cref="ArgumentNullException"><paramref name="errorCodes"/> or <paramref name="code"/> is <see langword="null"/>.</exception>
/// <exception cref="ArgumentException">
/// <paramref name="code"/> is empty or white space, or no <c>public const string</c> of <paramref name="errorCodes"/> with
/// that value carries <see cref="ErrorCodeStatusAttribute"/>.
/// </exception>
[PublicAPI]
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, AllowMultiple = true, Inherited = false)]
public sealed class ProducesErrorCodeAttribute(
    [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicFields)] Type errorCodes,
    string code
) : Attribute
{
    /// <summary>The <c>*ErrorCodes</c> class that declares the code.</summary>
    public Type ErrorCodes { get; } = Argument.IsNotNull(errorCodes);

    /// <summary>The error code.</summary>
    public string Code { get; } = Argument.IsNotNullOrWhiteSpace(code);

    /// <summary>
    /// The statuses of the responses that carry the code, from the constant's <see cref="ErrorCodeStatusAttribute"/>, in
    /// its order.
    /// </summary>
    public IReadOnlyList<int> Statuses { get; } = _ReadStatuses(errorCodes, code);

    private static int[] _ReadStatuses(
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicFields)] Type errorCodes,
        string code
    )
    {
        // Two constants may hold one code (an alias); the declaration answers every status either one lists.
        var declarations = errorCodes
            .GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(field =>
                field is { IsLiteral: true, IsInitOnly: false }
                && field.FieldType == typeof(string)
                && string.Equals((string?)field.GetRawConstantValue(), code, StringComparison.Ordinal)
            )
            .Select(field => field.GetCustomAttribute<ErrorCodeStatusAttribute>())
            .OfType<ErrorCodeStatusAttribute>()
            .ToList();

        if (declarations.Count == 0)
        {
            throw new ArgumentException(
                $"'{errorCodes.FullName}' declares no public const string '{code}' marked [ErrorCodeStatus]. Declare the code "
                    + "there with the statuses that carry it.",
                nameof(code)
            );
        }

        // A field code travels in the errors map of a 422, keyed by field, never as the response's own error.code.
        if (declarations.Exists(declaration => declaration.IsFieldError))
        {
            throw new ArgumentException(
                $"'{code}' is a field error code ([ErrorCodeStatus(IsFieldError = true)]); it is not an operation's error code.",
                nameof(code)
            );
        }

        int[] statuses = [.. declarations.SelectMany(declaration => declaration.Statuses).Distinct()];

        return statuses.All(status => status is >= 400 and <= 599)
            ? statuses
            : throw new ArgumentException(
                $"'{code}' lists a status outside 400 to 599 in its [ErrorCodeStatus]; a problem response is an error.",
                nameof(code)
            );
    }
}
