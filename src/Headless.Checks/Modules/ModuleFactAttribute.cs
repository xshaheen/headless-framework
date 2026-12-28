// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.ComponentModel;

namespace Headless.Hosting;

/// <summary>
/// One thing an assembly declares, such as an endpoint group. Generated code writes it so that the build of the host can
/// compare what its projects declare. The running application never reads it.
/// </summary>
/// <param name="kind">What <paramref name="subject"/> is, such as <c>endpoint-group</c>. A reader ignores a kind it does not know.</param>
/// <param name="subject">The declaring type.</param>
[AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class ModuleFactAttribute(string kind, Type subject) : Attribute
{
    /// <summary>What <see cref="Subject"/> is.</summary>
    public string Kind { get; } = kind;

    /// <summary>The declaring type.</summary>
    public Type Subject { get; } = subject;

    /// <summary>The durable name of the declaration, when it has one that a rename of the type must not change.</summary>
    public string? Identity { get; init; }

    /// <summary>The type the declaration is about, such as the closed interface that a request handler implements.</summary>
    public Type? Related { get; init; }

    /// <summary>
    /// The member of <see cref="Subject"/> that holds the declaration, when it is one of several, such as a topic field.
    /// </summary>
    public string? Member { get; init; }

    /// <summary>
    /// Whether another host or service uses the declaration, so that the host's build does not report it as unused.
    /// </summary>
    public bool ConsumedElsewhere { get; init; }
}
