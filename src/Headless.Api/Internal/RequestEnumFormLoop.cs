// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Api;

/// <summary>
/// A place where a form type contains itself: names under <paramref name="Inner"/> mean what they mean under
/// <paramref name="Outer"/>. A tree node's <c>Children[]</c> repeats the node at the root, so
/// <c>Children[].Status</c> is its <c>Status</c>.
/// </summary>
/// <param name="Inner">The path of the repeated type, always longer than <paramref name="Outer"/>, its prefix.</param>
/// <param name="Outer">The path of the type it repeats; empty at the root.</param>
internal sealed record RequestEnumFormLoop(string Inner, string Outer)
{
    /// <summary>Reads one level of <paramref name="name"/> as the level outside it.</summary>
    /// <returns><see langword="null"/> when the name is not under <see cref="Inner"/>.</returns>
    public string? Unwind(string name)
    {
        if (!name.StartsWith(Inner, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var rest = name.AsSpan(Inner.Length);

        return rest switch
        {
            ['.', .. var member] when Outer.Length == 0 => member.ToString(),
            ['.' or '[', ..] => string.Concat(Outer, rest),
            // Inner is only the start of a longer member name, such as Next in NextStep.
            _ => null,
        };
    }
}
