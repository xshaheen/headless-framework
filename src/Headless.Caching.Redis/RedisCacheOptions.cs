// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;
using Headless.ConfigurationSchema;
using StackExchange.Redis;

namespace Headless.Caching;

/// <summary>Configuration options for <see cref="RedisCache"/>.</summary>
[PublicAPI]
[ConfigurationSchema(SectionPath, AllowNamedSections = true, ExclusionPaths = [nameof(ConnectionMultiplexer)])]
public sealed class RedisCacheOptions : CacheOptions
{
    /// <summary>
    /// The canonical configuration section path for Redis cache options (<c>Headless:Caching:Redis</c>).
    /// Default registrations bind this section; named registrations bind <c>Headless:Caching:Redis:{name}</c>.
    /// </summary>
    public const string SectionPath = "Headless:Caching:Redis";

    /// <summary>
    /// Gets or sets the StackExchange.Redis connection multiplexer used for all cache operations. Left unset, it
    /// resolves to the <see cref="IConnectionMultiplexer"/> registered in the service collection, the same one the
    /// Redis distributed-lock provider uses.
    /// </summary>
    public IConnectionMultiplexer ConnectionMultiplexer { get; set; } = null!;

    /// <summary>
    /// Gets or sets the StackExchange.Redis command flags applied to all read operations (for example
    /// <c>CommandFlags.PreferReplica</c> to route reads to replicas). Defaults to <c>CommandFlags.None</c>
    /// (primary node reads).
    /// </summary>
    public CommandFlags ReadMode { get; set; } = CommandFlags.None;

    /// <summary>
    /// How long a Family-2 tag/clear invalidation marker fetched from Redis is reused from the process-local
    /// marker cache before it is re-fetched on the next read that needs it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <c>RemoveByTagAsync</c>/<c>ClearAsync</c> write O(1) timestamp markers in Redis; reads compare a tagged
    /// entry's birth time against the newest applicable marker. To avoid a Redis round-trip on every read, each
    /// instance caches resolved markers for this window. A larger window cuts marker round-trips at the cost of a
    /// longer cross-instance visibility lag for a marker bumped by another instance (the physical TTL still
    /// backstops staleness). The instance that issues the bump invalidates immediately on its own next read.
    /// </para>
    /// <para>The default of 2 seconds balances read overhead against cross-instance propagation latency.</para>
    /// </remarks>
    public TimeSpan TagMarkerRefreshWindow { get; set; } = TimeSpan.FromSeconds(2);
}

internal sealed class RedisCacheOptionsValidator : AbstractValidator<RedisCacheOptions>
{
    public RedisCacheOptionsValidator()
    {
        RuleFor(x => x.KeyPrefix)
            .Cascade(CascadeMode.Stop)
            .NotNull()
            .Must(prefix => !prefix.Contains('\0', StringComparison.Ordinal))
            .WithMessage("Redis cache key prefixes must not contain NUL characters.");
        // The configuration binder ignores `required`, so an entry bound without a Duration arrives here with zero.
        RuleFor(x => x.DefaultEntryOptions!.Value.Duration)
            .GreaterThan(TimeSpan.Zero)
            .When(x => x.DefaultEntryOptions.HasValue)
            .OverridePropertyName(
                $"{nameof(RedisCacheOptions.DefaultEntryOptions)}.{nameof(CacheEntryOptions.Duration)}"
            )
            .WithMessage(
                "DefaultEntryOptions needs a Duration greater than zero. Without one, every entry written with it expires at once."
            );
        RuleFor(x => x.ConnectionMultiplexer)
            .NotNull()
            .WithMessage("Set ConnectionMultiplexer or register an IConnectionMultiplexer in the service collection.");
        RuleFor(x => x.ReadMode).IsInEnum();
        RuleFor(x => x.TagMarkerRefreshWindow).GreaterThan(TimeSpan.Zero);
    }
}
