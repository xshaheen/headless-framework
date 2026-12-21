// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using System.Text.Json.Serialization;

namespace Headless.Authentication.Internal;

#pragma warning disable MA0048 // Topic file: JSON serialization context and its internal wire types.

internal sealed record StoredFactorProof(
    [property: JsonPropertyName("m")] string Method,
    [property: JsonPropertyName("a")] AssuranceLevel AssuranceLevel,
    [property: JsonPropertyName("t")] DateTimeOffset ProvedAt,
    [property: JsonPropertyName("c")] AuthenticationFactorCategory Category = AuthenticationFactorCategory.None
);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
)]
[JsonSerializable(typeof(List<StoredFactorProof>))]
[JsonSerializable(typeof(SessionDeviceMetadata))]
[JsonSerializable(typeof(Dictionary<string, string>))]
[JsonSerializable(typeof(ActorClaimWire))]
internal sealed partial class AuthenticationJsonContext : JsonSerializerContext;

internal sealed record ActorClaimWire
{
    [JsonPropertyName("sub")]
    public required string SubjectId { get; init; }

    [JsonPropertyName("sid")]
    public required string SessionId { get; init; }

    [JsonPropertyName("tenant_id")]
    public string? TenantId { get; init; }

    [JsonPropertyName("act")]
    public ActorClaimWire? Actor { get; init; }

    public static ActorClaimWire FromDomain(ActorClaim claim) =>
        new()
        {
            SubjectId = claim.SubjectId,
            SessionId = claim.SessionId.ToString("D"),
            TenantId = claim.TenantId,
            Actor = claim.Actor is null ? null : FromDomain(claim.Actor),
        };

    public ActorClaim ToDomain() =>
        new()
        {
            SubjectId = SubjectId,
            SessionId = Guid.Parse(SessionId, CultureInfo.InvariantCulture),
            TenantId = TenantId,
            Actor = Actor?.ToDomain(),
        };
}

internal static class AuthenticationJsonSerializer
{
    public static string SerializeFactorProofs(IReadOnlyList<AuthenticationMethodProof> proofs)
    {
        var list = new List<StoredFactorProof>(proofs.Count);

        foreach (var proof in proofs)
        {
            list.Add(new StoredFactorProof(proof.Method, proof.AssuranceLevel, proof.ProvedAt, proof.Category));
        }

        return JsonSerializer.Serialize(list, AuthenticationJsonContext.Default.ListStoredFactorProof);
    }

    public static IReadOnlyList<AuthenticationMethodProof> DeserializeFactorProofs(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        var list = JsonSerializer.Deserialize(json, AuthenticationJsonContext.Default.ListStoredFactorProof);

        if (list is null || list.Count == 0)
        {
            return [];
        }

        var result = new AuthenticationMethodProof[list.Count];

        for (var i = 0; i < list.Count; i++)
        {
            result[i] = new AuthenticationMethodProof
            {
                Method = list[i].Method,
                AssuranceLevel = list[i].AssuranceLevel,
                ProvedAt = list[i].ProvedAt,
                Category = list[i].Category,
            };
        }

        return result;
    }

    public static string? SerializeMetadata(IReadOnlyDictionary<string, string>? metadata)
    {
        if (metadata is null || metadata.Count == 0)
        {
            return null;
        }

        var dict = metadata is Dictionary<string, string> d
            ? d
            : new Dictionary<string, string>(metadata, StringComparer.Ordinal);
        return JsonSerializer.Serialize(dict, AuthenticationJsonContext.Default.DictionaryStringString);
    }

    public static IReadOnlyDictionary<string, string>? DeserializeMetadata(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        return JsonSerializer.Deserialize(json, AuthenticationJsonContext.Default.DictionaryStringString);
    }

    public static string? SerializeDeviceMetadata(SessionDeviceMetadata? metadata)
    {
        if (metadata is null)
        {
            return null;
        }

        return JsonSerializer.Serialize(metadata, AuthenticationJsonContext.Default.SessionDeviceMetadata);
    }

    public static SessionDeviceMetadata? DeserializeDeviceMetadata(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        return JsonSerializer.Deserialize(json, AuthenticationJsonContext.Default.SessionDeviceMetadata);
    }

    public static string SerializeActorClaim(ActorClaim claim)
    {
        return JsonSerializer.Serialize(
            ActorClaimWire.FromDomain(claim),
            AuthenticationJsonContext.Default.ActorClaimWire
        );
    }

    public static ActorClaim? DeserializeActorClaim(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        return JsonSerializer.Deserialize(json, AuthenticationJsonContext.Default.ActorClaimWire)?.ToDomain();
    }

    public static IReadOnlyList<AuthenticationMethodProof> MergeFactorProofs(
        IReadOnlyList<AuthenticationMethodProof> existing,
        IReadOnlyList<AuthenticationMethodProof> incoming
    )
    {
        var merged = new Dictionary<string, AuthenticationMethodProof>(StringComparer.Ordinal);

        foreach (var proof in existing)
        {
            if (!merged.TryGetValue(proof.Method, out var current) || proof.ProvedAt >= current.ProvedAt)
            {
                merged[proof.Method] = proof;
            }
        }

        foreach (var proof in incoming)
        {
            if (!merged.TryGetValue(proof.Method, out var current) || proof.ProvedAt >= current.ProvedAt)
            {
                merged[proof.Method] = proof;
            }
        }

        return [.. merged.Values];
    }

    public static SessionDeviceMetadata? MergeDeviceMetadata(
        SessionDeviceMetadata? existing,
        SessionDeviceMetadata? incoming
    )
    {
        if (incoming is null)
        {
            return existing;
        }

        if (existing is null)
        {
            return incoming;
        }

        IReadOnlyDictionary<string, string>? mergedProperties = existing.Properties;

        if (incoming.Properties is { Count: > 0 })
        {
            var dict = existing.Properties is null
                ? new Dictionary<string, string>(StringComparer.Ordinal)
                : new Dictionary<string, string>(existing.Properties, StringComparer.Ordinal);

            foreach (var (key, value) in incoming.Properties)
            {
                dict[key] = value;
            }

            mergedProperties = dict;
        }

        return new SessionDeviceMetadata
        {
            IpAddress = incoming.IpAddress ?? existing.IpAddress,
            UserAgent = incoming.UserAgent ?? existing.UserAgent,
            DeviceName = incoming.DeviceName ?? existing.DeviceName,
            Properties = mergedProperties,
        };
    }

    public static IReadOnlyDictionary<string, string>? MergeMetadata(
        IReadOnlyDictionary<string, string>? existing,
        IReadOnlyDictionary<string, string>? updates,
        IReadOnlyList<string>? keysToRemove = null
    )
    {
        if ((updates is null || updates.Count == 0) && (keysToRemove is null || keysToRemove.Count == 0))
        {
            return existing;
        }

        var dict = existing is null
            ? new Dictionary<string, string>(StringComparer.Ordinal)
            : new Dictionary<string, string>(existing, StringComparer.Ordinal);

        if (updates is not null)
        {
            foreach (var (key, value) in updates)
            {
                dict[key] = value;
            }
        }

        if (keysToRemove is not null)
        {
            foreach (var key in keysToRemove)
            {
                dict.Remove(key);
            }
        }

        return dict.Count == 0 ? null : dict;
    }
}
