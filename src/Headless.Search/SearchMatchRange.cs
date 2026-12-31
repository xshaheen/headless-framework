// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Runtime.InteropServices;

namespace Headless.Search;

/// <summary>Where a search term matched, as a range of UTF-16 code units in the original text.</summary>
/// <param name="Start">The zero-based index of the first matched character in the original text.</param>
/// <param name="Length">The number of UTF-16 code units the match covers; always greater than zero for a found match.</param>
[StructLayout(LayoutKind.Auto)]
public readonly record struct SearchMatchRange(int Start, int Length);
