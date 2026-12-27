// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Modules.SourceGenerator.DomainEventHandlers;

/// <summary>Whether generated code can register a class that handles a domain event.</summary>
internal enum DomainEventHandlerKind
{
    /// <summary>It handles one event type.</summary>
    OneEvent = 0,

    /// <summary>A class <c>H&lt;T&gt;</c> that implements <c>IDomainEventHandler&lt;T&gt;</c>, so it handles every event.</summary>
    EveryEvent = 1,

    /// <summary>Any other type with type parameters of its own or of a containing type. It can be the base of handlers.</summary>
    Generic = 2,

    /// <summary>The handler or its event is a struct.</summary>
    Struct = 3,

    /// <summary>The handler or its event is a private, protected, or file-local type.</summary>
    Inaccessible = 4,

    /// <summary>The event is an abstract class, an interface, or object, so the handler would never run.</summary>
    AbstractEvent = 5,

    /// <summary>
    /// A constructor takes the very handler that the class implements, or a collection of them. The container cannot
    /// choose what it wraps, and a registration would make it depend on itself.
    /// </summary>
    Decorator = 6,
}
