// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Modules.SourceGenerator.RequestHandlers;

/// <summary>Whether generated code can register a class that handles a request.</summary>
internal enum RequestHandlerKind
{
    Registrable = 0,

    /// <summary>A type with type parameters of its own or of a containing type. It can be the base of handlers.</summary>
    Generic = 1,

    /// <summary>The handler or its request is a struct.</summary>
    Struct = 2,

    /// <summary>The handler, its request, or its response is a private, protected, or file-local type.</summary>
    Inaccessible = 3,
}
