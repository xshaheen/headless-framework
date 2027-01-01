// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Headless.Api;

/// <summary>Names the GET operation that returns the strong entity tag an If-Match write accepts.</summary>
/// <remarks>
/// <para>
/// OpenAPI uses the declaration in place of same-path inference. The referenced GET must appear in the generated
/// document for the source to appear. The read may supply the header through runtime behavior that its response
/// metadata does not describe. The declaration affects OpenAPI generation only.
/// </para>
/// <para>
/// Call <c>WithEntityTagSource(...)</c> on a Minimal API endpoint or route group. On an MVC action or controller, put the
/// attribute; an action's own declaration overrides its controller's.
/// </para>
/// </remarks>
/// <param name="operationId">The source GET's published operation id.</param>
/// <exception cref="ArgumentNullException"><paramref name="operationId"/> is <see langword="null"/>.</exception>
/// <exception cref="ArgumentException"><paramref name="operationId"/> is empty or white space.</exception>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, Inherited = false, AllowMultiple = false)]
public sealed class EntityTagSourceAttribute(string operationId) : Attribute, IEntityTagSourceMetadata
{
    /// <inheritdoc />
    public string OperationId { get; } = Argument.IsNotNullOrWhiteSpace(operationId);
}
