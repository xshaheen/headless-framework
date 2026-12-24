// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;
using Headless.ConfigurationSchema;

namespace Headless.Imaging;

/// <summary>Options that govern the core imaging pipeline.</summary>
[PublicAPI]
[ConfigurationSchema(SectionPath)]
public sealed class ImagingOptions
{
    /// <summary>The canonical configuration section path for core imaging options (<c>Headless:Imaging</c>).</summary>
    public const string SectionPath = "Headless:Imaging";

    /// <summary>
    /// Gets or sets the resize mode applied when a caller passes
    /// <see cref="ImageResizeMode.Default"/> in <see cref="ImageResizeArgs.Mode"/>.
    /// Defaults to <see cref="ImageResizeMode.None"/>, which leaves the image at its original size.
    /// </summary>
    public ImageResizeMode DefaultResizeMode { get; set; } = ImageResizeMode.None;

    /// <summary>
    /// Gets or sets the largest encoded input, in bytes, that a resize, compress, or inspect call accepts. A longer
    /// input returns <see cref="ImageProcessState.Failed"/> before any contributor reads it. Defaults to 64 MiB.
    /// </summary>
    /// <remarks>
    /// A stream that cannot seek, such as an HTTP request body, is buffered in memory before the header is read, so
    /// this limit, not <c>MaxPixels</c>, bounds the memory one call can take. A non-seekable input stops being read
    /// one byte past the limit.
    /// </remarks>
    public long MaxInputBytes { get; set; } = 64 * 1024 * 1024;
}

internal sealed class ImagingOptionsValidator : AbstractValidator<ImagingOptions>
{
    public ImagingOptionsValidator()
    {
        RuleFor(x => x.DefaultResizeMode).IsInEnum();
        RuleFor(x => x.MaxInputBytes).GreaterThan(0);
    }
}
