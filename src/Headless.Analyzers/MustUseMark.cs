// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Analyzers;

/// <summary>Whether a symbol carries <c>[MustUse]</c> and any optional fix guidance it provides.</summary>
internal readonly struct MustUseMark(bool isRequired, string? guidance)
{
    public static readonly MustUseMark None;

    public bool IsRequired { get; } = isRequired;

    public string? Guidance { get; } = guidance;
}
