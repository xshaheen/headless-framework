// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using System.Text.Json.Serialization;
using Headless.Sql;

namespace Headless.Jobs.Internal;

/// <summary>
/// The list-valued columns (retry delays, declared decision paths), stored as JSON arrays on every engine. A delay is
/// written in the constant ("c") time-span format.
/// </summary>
internal static class JobsStoreJson
{
    public static string? Serialize(TimeSpan[]? value)
    {
        return value is null ? null : JsonSerializer.Serialize(value, JobsStoreJsonContext.Default.TimeSpanArray);
    }

    public static string? Serialize(string[]? value)
    {
        return value is null ? null : JsonSerializer.Serialize(value, JobsStoreJsonContext.Default.StringArray);
    }

    public static TimeSpan[]? DeserializeDelays(string? json)
    {
        return json is null ? null : JsonSerializer.Deserialize(json, JobsStoreJsonContext.Default.TimeSpanArray);
    }

    public static string[]? DeserializeStrings(string? json)
    {
        return json is null ? null : JsonSerializer.Deserialize(json, JobsStoreJsonContext.Default.StringArray);
    }

    public static JobsCommand Delays(this JobsCommand command, string name, TimeSpan[]? value)
    {
        return command.Set(name, SqlColumnType.Json, Serialize(value));
    }

    public static JobsCommand Strings(this JobsCommand command, string name, string[]? value)
    {
        return command.Set(name, SqlColumnType.Json, Serialize(value));
    }
}

[JsonSerializable(typeof(TimeSpan[]))]
[JsonSerializable(typeof(string[]))]
internal sealed partial class JobsStoreJsonContext : JsonSerializerContext;
