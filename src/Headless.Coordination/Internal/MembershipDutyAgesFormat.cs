// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text;
using System.Text.Json;

namespace Headless.Coordination;

/// <summary>
/// The stored form of a heartbeat's duty ages, shared by every membership store: a JSON object mapping each duty name to
/// whole milliseconds since its last progress.
/// </summary>
internal static class MembershipDutyAgesFormat
{
    // Far above any takeover window, and far enough below TimeSpan.MaxValue that the election's sums over a stored age
    // cannot overflow. One corrupt or hostile value must not fail the liveness read every snapshot consumer shares.
    private static readonly long _MaxAgeMilliseconds = (long)TimeSpan.FromDays(3650).TotalMilliseconds;

    /// <summary>Returns the stored JSON, or <see langword="null"/> for an empty map so stores keep the column empty.</summary>
    public static string? Serialize(IReadOnlyDictionary<string, TimeSpan> dutyAges)
    {
        if (dutyAges.Count == 0)
        {
            return null;
        }

        using var buffer = new MemoryStream();

        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();

            foreach (var (name, age) in dutyAges)
            {
                // A negative age would only come from a clock fault; publish it as fresh rather than drop the duty.
                writer.WriteNumber(name, Math.Max(0L, (long)age.TotalMilliseconds));
            }

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
    }

    /// <summary>
    /// Reads stored duty ages. A missing or malformed value reads as an empty map and a malformed entry is skipped,
    /// because the same read feeds every snapshot consumer and one bad row must not fail it.
    /// </summary>
    public static Dictionary<string, TimeSpan> Parse(string? json)
    {
        var ages = new Dictionary<string, TimeSpan>(StringComparer.Ordinal);

        if (string.IsNullOrWhiteSpace(json))
        {
            return ages;
        }

        try
        {
            using var document = JsonDocument.Parse(json);

            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return ages;
            }

            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (
                    property.Value.ValueKind == JsonValueKind.Number
                    && property.Value.TryGetInt64(out var milliseconds)
                    && milliseconds >= 0
                )
                {
                    ages[property.Name] = TimeSpan.FromMilliseconds(Math.Min(milliseconds, _MaxAgeMilliseconds));
                }
            }
        }
        catch (JsonException)
        {
            ages.Clear();
        }

        return ages;
    }
}
