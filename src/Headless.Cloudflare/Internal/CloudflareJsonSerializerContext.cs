// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Cloudflare;

[JsonSourceGenerationOptions(
    GenerationMode = JsonSourceGenerationMode.Metadata,
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    AllowTrailingCommas = true
)]
[JsonSerializable(typeof(CloudflareApiEnvelope))]
[JsonSerializable(typeof(CloudflareIpsEnvelope))]
[JsonSerializable(typeof(CloudflarePurgeUrlsRequest))]
[JsonSerializable(typeof(CloudflarePurgeFilesRequest))]
[JsonSerializable(typeof(CloudflarePurgeTagsRequest))]
[JsonSerializable(typeof(CloudflarePurgePrefixesRequest))]
[JsonSerializable(typeof(CloudflarePurgeHostsRequest))]
[JsonSerializable(typeof(CloudflarePurgeEverythingRequest))]
internal sealed partial class CloudflareJsonSerializerContext : JsonSerializerContext;

/// <summary>The <c>success</c> and <c>errors</c> members every Cloudflare API v4 response carries.</summary>
internal sealed class CloudflareApiEnvelope
{
    [JsonPropertyName("success")]
    public bool Success { get; init; }

    [JsonPropertyName("errors")]
    public List<CloudflareApiErrorWire>? Errors { get; init; }
}

internal sealed class CloudflareApiErrorWire
{
    [JsonPropertyName("code")]
    public int Code { get; init; }

    [JsonPropertyName("message")]
    public string? Message { get; init; }
}

/// <summary>The response of <c>GET /client/v4/ips</c>.</summary>
internal sealed class CloudflareIpsEnvelope
{
    [JsonPropertyName("success")]
    public bool Success { get; init; }

    [JsonPropertyName("result")]
    public CloudflareIpsResult? Result { get; init; }
}

internal sealed class CloudflareIpsResult
{
    [JsonPropertyName("ipv4_cidrs")]
    public List<string>? Ipv4Cidrs { get; init; }

    [JsonPropertyName("ipv6_cidrs")]
    public List<string>? Ipv6Cidrs { get; init; }

    [JsonPropertyName("jdcloud_cidrs")]
    public List<string>? JdCloudCidrs { get; init; }
}

internal sealed class CloudflarePurgeUrlsRequest
{
    [JsonPropertyName("files")]
    public required IReadOnlyList<string> Files { get; init; }
}

internal sealed class CloudflarePurgeFilesRequest
{
    [JsonPropertyName("files")]
    public required IReadOnlyList<CloudflarePurgeFileWire> Files { get; init; }
}

internal sealed class CloudflarePurgeFileWire
{
    [JsonPropertyName("url")]
    public required string Url { get; init; }

    [JsonPropertyName("headers")]
    public IReadOnlyDictionary<string, string>? Headers { get; init; }
}

internal sealed class CloudflarePurgeTagsRequest
{
    [JsonPropertyName("tags")]
    public required IReadOnlyList<string> Tags { get; init; }
}

internal sealed class CloudflarePurgePrefixesRequest
{
    [JsonPropertyName("prefixes")]
    public required IReadOnlyList<string> Prefixes { get; init; }
}

internal sealed class CloudflarePurgeHostsRequest
{
    [JsonPropertyName("hosts")]
    public required IReadOnlyList<string> Hosts { get; init; }
}

internal sealed class CloudflarePurgeEverythingRequest
{
    [JsonPropertyName("purge_everything")]
    public bool PurgeEverything { get; init; } = true;
}
