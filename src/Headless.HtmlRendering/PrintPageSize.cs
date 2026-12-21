// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.HtmlRendering;

/// <summary>Standard page sizes for <see cref="PrintDocumentLayout"/> <c>@page</c> rules.</summary>
[PublicAPI]
public enum PrintPageSize
{
    /// <summary>ISO A4 (210mm × 297mm).</summary>
    A4 = 0,

    /// <summary>US Letter (8.5in × 11in).</summary>
    Letter = 1,

    /// <summary>US Legal (8.5in × 14in).</summary>
    Legal = 2,

    /// <summary>80mm continuous thermal receipt roll (<c>80mm auto</c>).</summary>
    Thermal80mm = 3,
}
