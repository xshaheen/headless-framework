// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.HtmlRendering;

/// <summary>Page orientation for <see cref="PrintDocumentLayout"/> <c>@page</c> rules.</summary>
[PublicAPI]
public enum PrintOrientation
{
    /// <summary>Vertical portrait page orientation.</summary>
    Portrait = 0,

    /// <summary>Horizontal landscape page orientation.</summary>
    Landscape = 1,
}
