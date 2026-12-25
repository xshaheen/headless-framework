// Copyright (c) Mahmoud Shaheen. All rights reserved.

#pragma warning disable CA2225 // FromImage is the named alternate; the rule accepts only a name built from the source type's name.
using Headless.Primitives;

namespace Headless.Api;

/// <summary>
/// API response view for a stored image resource. Extends <see cref="FileView"/> with
/// image-specific metadata (dimensions, caption).
/// </summary>
public sealed class ImageView : FileView
{
    /// <summary>Optional caption or alt-text for the image.</summary>
    public string? Caption { get; init; }

    /// <summary>Image width in pixels, or <see langword="null"/> when not available.</summary>
    public int? Width { get; init; }

    /// <summary>Image height in pixels, or <see langword="null"/> when not available.</summary>
    public int? Height { get; init; }

    /// <summary>
    /// Maps a domain <see cref="StoredImage"/> to an <see cref="ImageView"/>.
    /// Returns <see langword="null"/> when <paramref name="operand"/> is <see langword="null"/>.
    /// </summary>
    [return: NotNullIfNotNull(nameof(operand))]
    public static ImageView? FromImage(StoredImage? operand)
    {
        return operand;
    }

    /// <summary>
    /// Implicitly converts a domain <see cref="StoredImage"/> to an <see cref="ImageView"/>.
    /// Returns <see langword="null"/> when <paramref name="operand"/> is <see langword="null"/>.
    /// </summary>
    [return: NotNullIfNotNull(nameof(operand))]
    public static implicit operator ImageView?(StoredImage? operand)
    {
        if (operand is null)
        {
            return null;
        }

        return new()
        {
            Id = operand.Id,
            FileName = operand.DisplayName,
            Url = operand.Url,
            Length = operand.Length,
            ContentType = operand.ContentType,
            UploadedAt = operand.UploadedAt,
            Caption = operand.Caption,
            Width = operand.Width,
            Height = operand.Height,
        };
    }
}
