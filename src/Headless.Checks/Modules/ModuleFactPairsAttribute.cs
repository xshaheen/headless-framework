// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.ComponentModel;

namespace Headless.Hosting;

/// <summary>
/// Several things of one kind that an assembly declares, each with the type it is about, such as a request handler with
/// the closed interface it implements. It states the same as one <see cref="ModuleFactAttribute"/> with a
/// <see cref="ModuleFactAttribute.Related"/> type for each pair, and it compiles much faster, because the compiler binds
/// every attribute on its own. Generated code writes it, and the running application never reads it.
/// </summary>
/// <param name="kind">What every subject is. A reader ignores a kind it does not know.</param>
/// <param name="subjectsAndRelated">A declaring type, then the type it is about, then the next declaring type.</param>
[AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class ModuleFactPairsAttribute(string kind, params Type[] subjectsAndRelated) : Attribute
{
    /// <summary>What every subject is.</summary>
    public string Kind { get; } = kind;

    /// <summary>A declaring type, then the type it is about, then the next declaring type.</summary>
    public Type[] SubjectsAndRelated { get; } = subjectsAndRelated;
}
