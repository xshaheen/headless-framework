// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Headless.Api;

/// <summary>Names the GET operation that returns the strong entity tag an If-Match write accepts.</summary>
/// <remarks>
/// OpenAPI uses the declaration in place of same-path inference. The id must name a GET in the generated document
/// for the source to appear. The read may supply the header through runtime behavior that its response metadata
/// does not describe. The declaration affects OpenAPI generation only.
/// </remarks>
/// <param name="operationId">The source GET's published operation id.</param>
/// <exception cref="ArgumentNullException"><paramref name="operationId"/> is <see langword="null"/>.</exception>
/// <exception cref="ArgumentException"><paramref name="operationId"/> is empty or white space.</exception>
[PublicAPI]
[AttributeUsage(AttributeTargets.Method, Inherited = false, AllowMultiple = false)]
public sealed class EntityTagSourceAttribute(string operationId) : Attribute
{
    /// <summary>The published operation id of the source GET.</summary>
    public string OperationId { get; } = Argument.IsNotNullOrWhiteSpace(operationId);
}
