// Copyright (c) Mahmoud Shaheen. All rights reserved.

#pragma warning disable MA0048 // The serializer context and the helper that is its only user.

using System.Text.Json;
using System.Text.Json.Serialization;

namespace Headless.Jobs;

/// <summary>The stored form of a policy's calendar, shared by the relational stores.</summary>
internal static class SchedulePolicyJson
{
    public static string Serialize(SchedulePolicy policy)
    {
        return JsonSerializer.Serialize(policy, SchedulePolicyJsonContext.Default.SchedulePolicy);
    }

    public static SchedulePolicy Deserialize(string json)
    {
        return JsonSerializer.Deserialize(json, SchedulePolicyJsonContext.Default.SchedulePolicy)
            ?? throw new JsonException("A stored schedule policy definition is null.");
    }
}

[JsonSerializable(typeof(SchedulePolicy))]
internal sealed partial class SchedulePolicyJsonContext : JsonSerializerContext;
