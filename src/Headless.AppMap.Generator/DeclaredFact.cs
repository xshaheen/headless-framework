// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Reflection.Metadata;

namespace Headless.AppMap.Generator;

/// <summary>One <c>ModuleFactAttribute</c> of an assembly.</summary>
/// <param name="Kind">What <paramref name="Subject"/> is.</param>
/// <param name="Subject">The declaring type.</param>
/// <param name="Identity">The durable name of the declaration, or <see langword="null"/>.</param>
/// <param name="Related">The type the declaration is about, or <see langword="null"/>.</param>
/// <param name="Others">The named values this tool gives no meaning, by name. A newer package may state one.</param>
internal sealed record DeclaredFact(
    string Kind,
    TypeName Subject,
    string? Identity,
    TypeName? Related,
    IReadOnlyList<KeyValuePair<string, object>> Others
);
