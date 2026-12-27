// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Primitives;
using Headless.Serializer;
using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace Headless.EntityFramework;

/// <summary>
/// Structural comparer for a <see cref="StoredFile"/> column stored as JSON. Equality covers the members the JSON
/// converter stores for the declared type, so it answers the same question as comparing the stored JSON, without
/// serializing on every change-detection pass.
/// </summary>
internal sealed class FileValueComparer(JsonSerializerOptions options)
    : ValueComparer<StoredFile?>(
        (left, right) => HeadlessMediaComparison.AreEqual(left, right, options),
        value => HeadlessMediaComparison.GetHashCode(value),
        value => HeadlessMediaComparison.SnapshotFile(value, options)
    ),
        IStorageJsonValueComparer
{
    public FileValueComparer()
        : this(JsonConstants.DefaultStorageJsonOptions) { }

    ValueComparer IStorageJsonValueComparer.WithEnumNaming(EnumNaming naming) =>
        new FileValueComparer(naming.StorageJsonOptions);
}

/// <summary>Structural comparer for a <see cref="StoredImage"/> column stored as JSON; see <see cref="FileValueComparer"/>.</summary>
internal sealed class ImageValueComparer(JsonSerializerOptions options)
    : ValueComparer<StoredImage?>(
        (left, right) => HeadlessMediaComparison.AreEqual(left, right, options),
        value => HeadlessMediaComparison.GetHashCode(value),
        value => HeadlessMediaComparison.SnapshotImage(value, options)
    ),
        IStorageJsonValueComparer
{
    public ImageValueComparer()
        : this(JsonConstants.DefaultStorageJsonOptions) { }

    ValueComparer IStorageJsonValueComparer.WithEnumNaming(EnumNaming naming) =>
        new ImageValueComparer(naming.StorageJsonOptions);
}

internal static class HeadlessMediaComparison
{
    public static bool AreEqual(StoredFile? left, StoredFile? right, JsonSerializerOptions options)
    {
        if (ReferenceEquals(left, right))
        {
            return true;
        }

        if (left is null || right is null)
        {
            return false;
        }

        return string.Equals(left.Id, right.Id, StringComparison.Ordinal)
            && string.Equals(left.DisplayName, right.DisplayName, StringComparison.Ordinal)
            && string.Equals(left.SavedName, right.SavedName, StringComparison.Ordinal)
            && string.Equals(left.Url, right.Url, StringComparison.Ordinal)
            && string.Equals(left.ContentType, right.ContentType, StringComparison.Ordinal)
            // EqualsExact, because the stored JSON keeps the offset and Equals compares only the instant.
            && left.UploadedAt.EqualsExact(right.UploadedAt)
            && left.Length == right.Length
            && left.Private == right.Private
            && string.Equals(left.Md5, right.Md5, StringComparison.Ordinal)
            && _AreEqual(left.Container, right.Container)
            && HeadlessJsonValueEquality.AreEqual(left.Metadata, right.Metadata, options);
    }

    public static bool AreEqual(StoredImage? left, StoredImage? right, JsonSerializerOptions options)
    {
        return AreEqual((StoredFile?)left, right, options)
            && (
                left is null
                || (
                    string.Equals(left.Caption, right!.Caption, StringComparison.Ordinal)
                    && left.Width == right.Width
                    && left.Height == right.Height
                )
            );
    }

    public static int GetHashCode(StoredFile? value)
    {
        return value is null
            ? 0
            // Id is required, but JSON can still bind an explicit null to it, and hashing must not throw.
            : HashCode.Combine(
                value.Id is null ? 0 : StringComparer.Ordinal.GetHashCode(value.Id),
                value.Length,
                value.UploadedAt
            );
    }

    // The JSON comparer's snapshot was a round trip through the declared type, so a StoredFile snapshot is a StoredFile
    // even when the property holds a derived instance: only StoredFile members are stored for a StoredFile column.
    public static StoredFile? SnapshotFile(StoredFile? value, JsonSerializerOptions options)
    {
        return value is null
            ? null
            : new StoredFile
            {
                Id = value.Id,
                DisplayName = value.DisplayName,
                SavedName = value.SavedName,
                Url = value.Url,
                Container = _Copy(value.Container),
                ContentType = value.ContentType,
                UploadedAt = value.UploadedAt,
                Length = value.Length,
                Private = value.Private,
                Md5 = value.Md5,
                Metadata = _Copy(value.Metadata, options),
            };
    }

    public static StoredImage? SnapshotImage(StoredImage? value, JsonSerializerOptions options)
    {
        return value is null
            ? null
            : new StoredImage
            {
                Id = value.Id,
                DisplayName = value.DisplayName,
                SavedName = value.SavedName,
                Url = value.Url,
                Container = _Copy(value.Container),
                ContentType = value.ContentType,
                UploadedAt = value.UploadedAt,
                Length = value.Length,
                Private = value.Private,
                Md5 = value.Md5,
                Metadata = _Copy(value.Metadata, options),
                Caption = value.Caption,
                Width = value.Width,
                Height = value.Height,
            };
    }

    private static bool _AreEqual(string[]? left, string[]? right)
    {
        if (ReferenceEquals(left, right))
        {
            return true;
        }

        // String equality is ordinal, which is what the stored JSON compares.
        return left is not null && right is not null && left.AsSpan().SequenceEqual(right);
    }

    private static string[] _Copy(string[]? values) => values is null ? null! : [.. values];

    private static Dictionary<string, object?>? _Copy(
        Dictionary<string, object?>? metadata,
        JsonSerializerOptions options
    )
    {
        if (metadata is null)
        {
            return null;
        }

        // Snapshot with ordinal key comparison so change detection matches stored JSON keys even when the live
        // dictionary uses a case-insensitive comparer.
        var copy = new Dictionary<string, object?>(metadata.Count, StringComparer.Ordinal);

        foreach (var (key, value) in metadata)
        {
            copy[key] = HeadlessJsonValueEquality.Snapshot(value, options);
        }

        return copy;
    }
}
