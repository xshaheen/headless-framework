// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.ComponentModel;

namespace Headless.Hosting;

/// <summary>
/// Heads the <see cref="ModuleFactAttribute"/> values of an assembly. Only generated code writes it, and only builds and
/// tools read it. The running application reads it only to name a module in an error.
/// </summary>
/// <param name="factFormat">
/// The version of the fact format. A reader that knows another version skips the assembly's facts instead of misreading
/// them.
/// </param>
[AttributeUsage(AttributeTargets.Assembly)]
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class ModuleManifestAttribute(int factFormat) : Attribute
{
    /// <summary>The version of the fact format.</summary>
    public int FactFormat { get; } = factFormat;

    /// <summary>The assembly's generated module, or <see langword="null"/> when it has facts and nothing to register.</summary>
    public Type? Module { get; init; }
}
