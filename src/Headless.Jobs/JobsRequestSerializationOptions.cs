// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;

namespace Headless.Jobs;

/// <summary>
/// Immutable per-host settings controlling how job request payloads are converted to and from the byte
/// array representation stored in the persistence layer. Composed by <c>AddHeadlessJobs</c> from the
/// <c>JobsOptionsBuilder</c> configuration (<c>ConfigureRequestJsonOptions</c> / <c>UseGZipCompression</c>)
/// and registered as a singleton, so every <c>IHost</c> owns its own settings — there is no process-global
/// serializer state shared across hosts.
/// </summary>
public sealed class JobsRequestSerializationOptions
{
    /// <summary>Default maximum expanded size of a compressed job request: 64 MiB.</summary>
    public const int DefaultMaxDecompressedRequestBytes = 64 * 1024 * 1024;

    /// <summary>
    /// Shared instance carrying the default settings: default <see cref="JsonSerializerOptions"/> and no
    /// GZip compression. Used when a component operates outside a configured host.
    /// </summary>
    public static JobsRequestSerializationOptions Default { get; } = new();

    /// <summary>
    /// The <see cref="JsonSerializerOptions"/> used to serialize and deserialize job request payloads. Defaults to
    /// general-purpose options equivalent to <see cref="JsonSerializerOptions.Default"/>.
    /// </summary>
    /// <remarks>
    /// Payload metadata is resolved through these options' <see cref="JsonSerializerOptions.TypeInfoResolver"/>. The
    /// assigned options are made read-only, and a missing resolver is filled with the reflection-based resolver when the
    /// app allows reflection-based serialization. A trimmed or native AOT app must supply metadata for every request
    /// type, for example by inserting a <c>JsonSerializerContext</c> into
    /// <see cref="JsonSerializerOptions.TypeInfoResolverChain"/>.
    /// </remarks>
    public JsonSerializerOptions SerializerOptions
    {
        get;
        init => field = JobsRequestJson.Prepare(value);
    } = JobsRequestJson.DefaultOptions;

    /// <summary>
    /// Whether job request payloads are GZip-compressed. When <see langword="false"/> (default), requests
    /// are stored as plain UTF-8 JSON bytes without compression.
    /// </summary>
    public bool UseGZipCompression { get; init; }

    /// <summary>
    /// Maximum expanded size of a compressed job request accepted during reads (decompression-bomb guard).
    /// Defaults to <see cref="DefaultMaxDecompressedRequestBytes"/> (64 MiB).
    /// </summary>
    public int MaxDecompressedRequestBytes { get; init; } = DefaultMaxDecompressedRequestBytes;

    /// <summary>
    /// Whether this serializer reads the member names a generated schema declares. The schema names each member as
    /// declared, so a naming policy that changes more than case, or changes case on an exact-match serializer, drops
    /// every value sent under those names without an error.
    /// </summary>
    internal bool ReadsSchemaNames(JsonElement schema)
    {
        var policy = SerializerOptions.PropertyNamingPolicy;

        return policy is null || (SerializerOptions.PropertyNameCaseInsensitive && _Survives(schema, policy));
    }

    private static bool _Survives(JsonElement node, JsonNamingPolicy policy)
    {
        if (node.ValueKind != JsonValueKind.Object)
        {
            return true;
        }

        if (node.TryGetProperty("properties", out var properties))
        {
            foreach (var property in properties.EnumerateObject())
            {
                if (
                    !string.Equals(policy.ConvertName(property.Name), property.Name, StringComparison.OrdinalIgnoreCase)
                    || !_Survives(property.Value, policy)
                )
                {
                    return false;
                }
            }
        }

        if (node.TryGetProperty("$defs", out var definitions))
        {
            foreach (var definition in definitions.EnumerateObject())
            {
                if (!_Survives(definition.Value, policy))
                {
                    return false;
                }
            }
        }

        return (!node.TryGetProperty("items", out var items) || _Survives(items, policy))
            && (!node.TryGetProperty("additionalProperties", out var values) || _Survives(values, policy));
    }
}
