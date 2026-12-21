// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;
using Headless.ConfigurationSchema;

namespace Headless.Coordination.Redis;

/// <summary>Options for the Redis coordination backing store.</summary>
[PublicAPI]
[ConfigurationSchema(SectionPath)]
public sealed class RedisCoordinationOptions
{
    /// <summary>
    /// The canonical configuration section path for Redis coordination options (<c>Headless:Coordination:Redis</c>).
    /// </summary>
    public const string SectionPath = "Headless:Coordination:Redis";

    /// <summary>
    /// How often the background cleanup service scans for and deletes Redis keys belonging to node
    /// incarnations that have expired beyond <see cref="RedisKnownNodeRetention"/>. Must be positive.
    /// </summary>
    public TimeSpan RedisCleanupInterval { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// How long a node's Redis keys are retained after the node stops heartbeating. Keys older than this
    /// window are eligible for deletion by the cleanup service. Must be positive.
    /// </summary>
    public TimeSpan RedisKnownNodeRetention { get; set; } = TimeSpan.FromDays(7);
}

internal sealed class RedisCoordinationOptionsValidator : AbstractValidator<RedisCoordinationOptions>
{
    public RedisCoordinationOptionsValidator()
    {
        RuleFor(x => x.RedisCleanupInterval).GreaterThan(TimeSpan.Zero);
        RuleFor(x => x.RedisKnownNodeRetention).GreaterThan(TimeSpan.Zero);
    }
}
