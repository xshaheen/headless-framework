// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Modules.SourceGenerator.Registrations;
using Microsoft.CodeAnalysis;

namespace Headless.Modules.SourceGenerator;

/// <summary>A type that implements a role interface, before a section reduces it to its model.</summary>
/// <param name="Type">The type, which can be abstract, generic, or out of reach of generated code.</param>
/// <param name="Interface">The role interface as the type implements it, with its type arguments.</param>
/// <param name="Constructors">The type's constructors, read once for all its roles.</param>
/// <param name="Location">The type's name in its source.</param>
internal readonly record struct RoleCandidate(
    INamedTypeSymbol Type,
    INamedTypeSymbol Interface,
    ClassConstructors Constructors,
    Location Location
);
