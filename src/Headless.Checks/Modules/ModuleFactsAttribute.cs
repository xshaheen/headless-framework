// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.ComponentModel;

namespace Headless.Hosting;

/// <summary>
/// Several things of one kind that an assembly declares, when there is nothing to say about each one but its type. It
/// states the same as one <see cref="ModuleFactAttribute"/> for each type, and it compiles much faster, because the
/// compiler binds every attribute on its own. Generated code writes it, and the running application never reads it.
/// </summary>
/// <param name="kind">What every type in <paramref name="subjects"/> is. A reader ignores a kind it does not know.</param>
/// <param name="subjects">The declaring types.</param>
[AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class ModuleFactsAttribute(string kind, params Type[] subjects) : Attribute
{
    /// <summary>What every type in <see cref="Subjects"/> is.</summary>
    public string Kind { get; } = kind;

    /// <summary>The declaring types.</summary>
    public Type[] Subjects { get; } = subjects;
}
