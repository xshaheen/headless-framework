// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using System.Security.Cryptography;
using Headless.Checks;

namespace Headless.Jobs;

/// <summary>
/// Serializes and deserializes durable step results, checkpoints, and wait signal payloads using the host's
/// <see cref="JobsRequestSerializationOptions"/>, enforcing the configured uncompressed byte bound before any optional
/// GZip compression and handling both compressed and plain payloads transparently on read.
/// </summary>
internal static class JobsValueSerialization
{
    internal static byte[] Serialize(
        object? value,
        Type declaredType,
        JobsRequestSerializationOptions options,
        int maxUncompressedBytes
    ) => SerializeWithDigest(value, declaredType, options, maxUncompressedBytes).StoredPayload;

    internal static (byte[] StoredPayload, string UncompressedSha256Hex) SerializeWithDigest(
        object? value,
        Type declaredType,
        JobsRequestSerializationOptions options,
        int maxUncompressedBytes
    )
    {
        var (stored, digest, _) = SerializeWithDigestAndLength(value, declaredType, options, maxUncompressedBytes);
        return (stored, digest);
    }

    internal static (
        byte[] StoredPayload,
        string UncompressedSha256Hex,
        int UncompressedBytes
    ) SerializeWithDigestAndLength(
        object? value,
        Type declaredType,
        JobsRequestSerializationOptions options,
        int maxUncompressedBytes
    )
    {
        Argument.IsNotNull(declaredType);
        Argument.IsNotNull(options);
        Argument.IsPositive(maxUncompressedBytes);

        var jsonBytes = JsonSerializer.SerializeToUtf8Bytes(value, options.SerializerOptions.GetTypeInfo(declaredType));

        if (jsonBytes.Length > maxUncompressedBytes)
        {
            throw new InvalidOperationException(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Serialized job value size ({jsonBytes.Length} bytes) exceeds the configured maximum of {maxUncompressedBytes} bytes."
                )
            );
        }

        var digest = Convert.ToHexStringLower(SHA256.HashData(jsonBytes));
        var stored = options.UseGZipCompression ? JobsHelper.CompressUtf8Bytes(jsonBytes) : jsonBytes;
        return (stored, digest, jsonBytes.Length);
    }

    internal static T? Deserialize<T>(byte[] payload, JobsRequestSerializationOptions options, int maxDecompressedBytes)
    {
        Argument.IsNotNull(payload);
        Argument.IsNotNull(options);
        Argument.IsPositive(maxDecompressedBytes);

        var typeInfo = JobsRequestJson.TypeInfo<T>(options.SerializerOptions);

        if (!JobsHelper.HasGZipSentinel(payload))
        {
            return JsonSerializer.Deserialize(payload, typeInfo);
        }

        var jsonBytes = JobsHelper.DecompressBounded(payload, maxDecompressedBytes, "job value");
        return JsonSerializer.Deserialize(jsonBytes.Span, typeInfo);
    }
}
