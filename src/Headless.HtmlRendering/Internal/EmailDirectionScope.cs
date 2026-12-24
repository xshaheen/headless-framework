// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.HtmlRendering.Internal;

/// <summary>
/// Cascades an explicit <c>Dir</c> override from an enclosing email layout or container component to nested email
/// primitives so a <c>Dir="ltr"</c> section inside an RTL document flows through its children.
/// </summary>
internal sealed record EmailDirectionScope(string Direction);
