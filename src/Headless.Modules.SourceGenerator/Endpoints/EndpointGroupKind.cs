// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Modules.SourceGenerator.Endpoints;

/// <summary>Whether generated code can map a type that implements <c>IEndpointGroup</c>.</summary>
internal enum EndpointGroupKind
{
    Mappable = 0,

    /// <summary>An abstract type or an interface. It maps nothing itself and can be the base of groups.</summary>
    Abstract = 1,

    /// <summary>A type with type parameters of its own or of a containing type. It can be the base of groups too.</summary>
    Generic = 2,

    /// <summary>A private, protected, or file-local type.</summary>
    Inaccessible = 3,
}
