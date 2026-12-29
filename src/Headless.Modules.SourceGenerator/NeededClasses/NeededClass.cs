// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.SourceGenerators;

namespace Headless.Modules.SourceGenerator.NeededClasses;

/// <summary>A class of the project that a class with a role needs, directly or through another needed class.</summary>
/// <param name="TypeName">Its fully qualified name.</param>
/// <param name="Report">Why the module does not register it, or <see langword="null"/> when it does.</param>
internal sealed record NeededClass(string TypeName, DiagnosticInfo? Report);
