// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Api;

/// <summary>Endpoint metadata naming the GET operation that returns the strong entity tag an If-Match write accepts.</summary>
/// <remarks>Implemented by <see cref="EntityTagSourceAttribute"/>.</remarks>
public interface IEntityTagSourceMetadata
{
    /// <summary>The published OpenAPI operation id of the source GET.</summary>
    string OperationId { get; }
}
