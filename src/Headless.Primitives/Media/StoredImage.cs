// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.ComponentModel.DataAnnotations.Schema;

namespace Headless.Primitives;

/// <summary>A <see cref="StoredFile"/> that is an image, adding image-specific metadata (caption and pixel dimensions).</summary>
[PublicAPI]
[ComplexType]
public sealed class StoredImage : StoredFile
{
    /// <summary>A brief description of the image, intended for display as a caption or alt text.</summary>
    public string? Caption { get; init; }

    /// <summary>Image width in pixels.</summary>
    public int? Width { get; init; }

    /// <summary>Image height in pixels.</summary>
    public int? Height { get; init; }
}
