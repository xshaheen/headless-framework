// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Api;

/// <summary>Endpoint metadata naming the GET operation that returns the strong entity tag an If-Match write accepts.</summary>
/// <remarks>
/// Implemented by <see cref="EntityTagSourceAttribute"/> and <see cref="EntityTagSourceAttribute{TController}"/>.
/// A declaration names either a published OpenAPI operation id (<see cref="OperationId"/>) or an MVC controller and
/// action (<see cref="ControllerType"/> and <see cref="ActionName"/>). When both are set, <see cref="OperationId"/>
/// takes precedence.
/// </remarks>
[PublicAPI]
public interface IEntityTagSourceMetadata
{
    /// <summary>The published operation id of the source GET, when declared by operation id.</summary>
    string? OperationId { get; }

    /// <summary>
    /// The concrete routed MVC controller type that serves the source GET action, when declared by controller and
    /// action.
    /// </summary>
    Type? ControllerType { get; }

    /// <summary>The MVC action or method name on <see cref="ControllerType"/>, when declared by controller and action.</summary>
    string? ActionName { get; }
}
