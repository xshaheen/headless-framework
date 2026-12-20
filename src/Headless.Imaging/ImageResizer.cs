// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Imaging.Internal;
using Microsoft.Extensions.Options;

namespace Headless.Imaging;

/// <summary>
/// Default <see cref="IImageResizer"/> implementation that delegates to a chain of
/// <see cref="IImageResizerContributor"/> instances resolved from DI.
/// </summary>
/// <remarks>
/// Contributors are iterated in reverse registration order (last-registered wins). Each
/// contributor is given the same seekable stream; the stream is rewound to the beginning
/// after every attempt. If <see cref="ImageResizeArgs.Mode"/> is
/// <see cref="ImageResizeMode.Default"/>, it is replaced with
/// <see cref="ImagingOptions.DefaultResizeMode"/> before the first contributor is called.
/// If all contributors return <see cref="ImageProcessState.Unsupported"/>, the result is
/// <c>ImageStreamResizeResult.NotSupported()</c>.
/// </remarks>
internal sealed class ImageResizer(
    IEnumerable<IImageResizerContributor> contributors,
    IOptions<ImagingOptions> optionsAccessor
) : IImageResizer
{
    private readonly IEnumerable<IImageResizerContributor> _contributors = contributors.Reverse();
    private readonly ImagingOptions _imagingOptions = optionsAccessor.Value;

    /// <inheritdoc />
    public async Task<ImageStreamResizeResult> ResizeAsync(
        Stream stream,
        ImageResizeArgs args,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(stream);

        _ChangeDefaultResizeMode(args);

        if (!stream.CanRead)
        {
            return ImageStreamResizeResult.CannotRead();
        }

        var input = await InputLimit
            .PrepareAsync(stream, _imagingOptions.MaxInputBytes, cancellationToken)
            .ConfigureAwait(false);

        if (input is null)
        {
            return ImageStreamResizeResult.Failed(InputLimit.TooLargeError(_imagingOptions.MaxInputBytes));
        }

        stream = input;

        foreach (var resizerContributor in _contributors)
        {
            var result = await resizerContributor.TryResizeAsync(stream, args, cancellationToken).ConfigureAwait(false);

            _SeekToBegin(stream);

            if (result.State is ImageProcessState.Unsupported)
            {
                continue;
            }

            return result;
        }

        return ImageStreamResizeResult.NotSupported();
    }

    private void _ChangeDefaultResizeMode(ImageResizeArgs resizeArgs)
    {
        if (resizeArgs.Mode == ImageResizeMode.Default)
        {
            resizeArgs.Mode = _imagingOptions.DefaultResizeMode;
        }
    }

    private static void _SeekToBegin(Stream stream)
    {
        if (stream.CanSeek)
        {
            stream.Seek(0, SeekOrigin.Begin);
        }
    }
}
