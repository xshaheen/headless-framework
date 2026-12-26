// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Headless.Features;

/// <summary>
/// A feature key without its value type, for the calls that take several features at once. Declare a
/// <see cref="Feature{T}"/>; use <see cref="FromRuntimeName{T}"/> for a name that exists only at run time.
/// </summary>
[PublicAPI]
public abstract class Feature
{
    private protected Feature(string name)
    {
        Name = Argument.IsNotNullOrWhiteSpace(name);
    }

    /// <summary>Gets the name the feature is defined and stored under.</summary>
    public string Name { get; }

    /// <summary>
    /// Makes the key of a feature whose name is known only at run time, such as one an administrator picked from a list.
    /// </summary>
    /// <typeparam name="T">
    /// The type of the value. <see cref="string"/> reads and writes the stored text of any feature.
    /// </typeparam>
    /// <param name="name">The name of the feature.</param>
    /// <returns>The key. It says nothing about whether the feature is defined.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="name"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="name"/> is empty or white space.</exception>
    public static Feature<T> FromRuntimeName<T>(string name)
    {
        return new Feature<T>(name);
    }

    /// <summary>Returns the name.</summary>
    public override string ToString() => Name;
}

/// <summary>
/// Names one feature and fixes the type of its value. Declare it once in a <c>static readonly</c> field:
/// <c>public static readonly Feature&lt;bool&gt; Export = new("Reports.Export");</c>
/// </summary>
/// <remarks>A string value is stored as it is and every other type as JSON.</remarks>
/// <typeparam name="T">The type of the value; <see cref="bool"/> for a feature that is on or off.</typeparam>
/// <param name="name">The name the feature is defined and stored under. A blank one is refused.</param>
[PublicAPI]
public sealed class Feature<T>(string name) : Feature(name);
