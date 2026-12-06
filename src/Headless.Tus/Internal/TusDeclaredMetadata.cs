// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Tus.Internal;

/// <summary>
/// Reads the file name and content type a client declares in an upload's metadata. Clients disagree on the fields:
/// tus-js-client's documentation uses <c>filename</c> and <c>filetype</c>, and Uppy also sends <c>name</c> and
/// <c>type</c>. The endpoint's own rules and the public <c>FileName</c> and <c>ContentType</c> properties read them
/// the same way, so an application sees the value a rule checked.
/// </summary>
internal static class TusDeclaredMetadata
{
    public static readonly string[] FileNameKeys = ["filename", "name"];

    public static readonly string[] ContentTypeKeys = ["filetype", "type"];

    /// <summary>The first of <paramref name="keys"/> with a value that is not empty or white space.</summary>
    public static string? FirstValue(IReadOnlyDictionary<string, string> metadata, ReadOnlySpan<string> keys)
    {
        foreach (var key in keys)
        {
            if (metadata.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value))
            {
                return value;
            }
        }

        return null;
    }

    public static string? FileName(IReadOnlyDictionary<string, string> metadata)
    {
        return FirstValue(metadata, FileNameKeys);
    }

    public static string? ContentType(IReadOnlyDictionary<string, string> metadata)
    {
        return NormalizeContentType(FirstValue(metadata, ContentTypeKeys));
    }

    /// <summary>
    /// <paramref name="declared"/> without its parameters (anything after <c>;</c>) and trimmed, or
    /// <see langword="null"/> when nothing is left.
    /// </summary>
    public static string? NormalizeContentType(string? declared)
    {
        if (declared is null)
        {
            return null;
        }

        var parameters = declared.IndexOf(';', StringComparison.Ordinal);
        var contentType = (parameters < 0 ? declared : declared[..parameters]).Trim();

        return contentType.Length == 0 ? null : contentType;
    }
}
