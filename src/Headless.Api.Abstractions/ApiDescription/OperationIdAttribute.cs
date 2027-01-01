// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Headless.Api;

/// <summary>Sets the operation id the API document publishes for the decorated action or Minimal API handler.</summary>
/// <remarks>
/// <para>
/// The id wins over an endpoint or route name (<c>WithName</c>, <c>[HttpGet(Name = ...)]</c>) and over the id derived
/// from the controller and action, the handler or request, or the path. Unlike an endpoint name, it registers nothing
/// for link generation, so two endpoints published in different documents, such as two API surfaces, may carry the same
/// id. Inside one document the id must be unique: two operations with the same explicit id fail the document when it is
/// generated, and an id the framework derived that collides with it yields: a handler's name to its path's id, any
/// other to a number (<c>Orders_Get2</c>).
/// </para>
/// <para>
/// Minimal API endpoints apply it with <c>WithOperationId(...)</c>; the innermost one wins, so an endpoint's own id
/// beats its route group's. It changes the document only.
/// </para>
/// </remarks>
/// <param name="operationId">The operation id, such as <c>Orders_Get</c>. Must not be empty or white space.</param>
/// <exception cref="ArgumentNullException"><paramref name="operationId"/> is <see langword="null"/>.</exception>
/// <exception cref="ArgumentException"><paramref name="operationId"/> is empty or white space.</exception>
[AttributeUsage(AttributeTargets.Method, Inherited = false, AllowMultiple = false)]
public sealed class OperationIdAttribute(string operationId) : Attribute
{
    /// <summary>The operation id the API document publishes.</summary>
    public string OperationId { get; } = Argument.IsNotNullOrWhiteSpace(operationId);
}
