// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Generator.Primitives;

/// <summary>
/// Declares the prefix every value of a string ID starts with, such as <c>"ord-"</c>. The generator adds a
/// <c>Prefix</c> constant and a <c>New(Guid)</c> factory, and the constructor and <c>TryCreate</c> refuse a value that
/// does not carry the prefix, so an ID of another type fails instead of matching nothing.
/// </summary>
/// <param name="prefix">
/// The prefix with its separator. It must be non-empty and contain no whitespace, and no other prefix in the assembly
/// may equal it, start with it, or be the start of it.
/// </param>
/// <remarks>A type with this attribute may omit <c>Validate</c>; the generator then supplies one that checks the prefix.</remarks>
[AttributeUsage(AttributeTargets.Class)]
public sealed class IdPrefixAttribute(string prefix) : Attribute
{
    /// <summary>Gets the prefix every value of the ID starts with.</summary>
    public string Prefix { get; } = prefix;
}
