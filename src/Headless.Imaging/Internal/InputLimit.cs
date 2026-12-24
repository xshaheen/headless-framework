// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;

namespace Headless.Imaging.Internal;

/// <summary>Applies <see cref="ImagingOptions.MaxInputBytes" /> before any contributor reads an input.</summary>
internal static class InputLimit
{
    /// <summary>
    /// Returns a seekable stream over the input, or <see langword="null" /> when the input is longer than
    /// <paramref name="maxBytes" />. A non-seekable input is buffered, and reading stops one byte past the limit.
    /// </summary>
    public static async Task<Stream?> PrepareAsync(Stream stream, long maxBytes, CancellationToken cancellationToken)
    {
        if (stream.CanSeek)
        {
            return stream.Length > maxBytes ? null : stream;
        }

        return await SeekableBuffer.ReadAsync(stream, maxBytes, cancellationToken).ConfigureAwait(false);
    }

    public static string TooLargeError(long maxBytes) =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"The image is larger than the {maxBytes}-byte limit set by ImagingOptions.MaxInputBytes."
        );
}
