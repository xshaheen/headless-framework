// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;
using Headless.ConfigurationSchema;

namespace Headless.Caching;

/// <summary>Configuration options for <see cref="InMemoryCache"/>.</summary>
[ConfigurationSchema(SectionPath, AllowNamedSections = true, ExclusionPaths = [nameof(SizeCalculator)])]
public sealed class InMemoryCacheOptions : CacheOptions
{
    /// <summary>
    /// The canonical configuration section path for in-memory cache options (<c>Headless:Caching:InMemory</c>).
    /// Default registrations bind this section; named registrations bind <c>Headless:Caching:InMemory:{name}</c>.
    /// </summary>
    public const string SectionPath = "Headless:Caching:InMemory";

    /// <summary>
    /// Gets or sets the maximum number of items the cache may hold before <see cref="CapacityPolicy"/> applies.
    /// <see langword="null"/> disables the item-count cap. Default: 10 000.
    /// </summary>
    public int? MaxItems { get; set; } = 10000;

    /// <summary>
    /// Gets or sets what a write does when the cache is at <see cref="MaxItems"/> or <see cref="MaxMemorySize"/>: evict
    /// least-recently-used entries, or refuse the write. Use <see cref="InMemoryCacheCapacityPolicy.RejectNewEntries"/>
    /// for entries whose loss is a security failure, such as attempt counters. It needs at least one of the two caps.
    /// Default: <see cref="InMemoryCacheCapacityPolicy.EvictLru"/>.
    /// </summary>
    public InMemoryCacheCapacityPolicy CapacityPolicy { get; set; } = InMemoryCacheCapacityPolicy.EvictLru;

    /// <summary>
    /// Gets or sets whether retrieved and stored values are deep-cloned (via JSON round-trip) so that
    /// mutations to the caller's copy do not corrupt the cached entry and vice versa. Adds serialization
    /// overhead on every read and write; enable only when cached objects are mutable and shared.
    /// Default: <see langword="false"/>.
    /// </summary>
    public bool CloneValues { get; set; }

    /// <summary>
    /// Gets or sets the maximum total memory footprint in bytes for all cached entries combined.
    /// Requires <see cref="SizeCalculator"/> to be set. <see langword="null"/> disables the memory cap.
    /// At the cap, <see cref="CapacityPolicy"/> decides between LRU eviction and refusing the write.
    /// </summary>
    public long? MaxMemorySize { get; set; }

    /// <summary>
    /// Gets or sets the function that returns the estimated size of a cached value in bytes. Required when
    /// <see cref="MaxMemorySize"/> or <see cref="MaxEntrySize"/> is set; the cache constructor throws
    /// <see cref="ArgumentException"/> if either cap is configured without a calculator.
    /// </summary>
    public Func<object?, long>? SizeCalculator { get; set; }

    /// <summary>
    /// Gets or sets the maximum size in bytes for a single cache entry. Requires <see cref="SizeCalculator"/>.
    /// An entry exceeding this limit is rejected: by default it is silently skipped; set
    /// <see cref="ShouldThrowOnMaxEntrySizeExceeded"/> to <see langword="true"/> to throw instead.
    /// </summary>
    public long? MaxEntrySize { get; set; }

    /// <summary>
    /// Gets or sets whether to throw <see cref="MaxEntrySizeExceededException"/> when a write is rejected
    /// because its size exceeds <see cref="MaxEntrySize"/>. Default: <see langword="false"/> (log and skip).
    /// </summary>
    public bool ShouldThrowOnMaxEntrySizeExceeded { get; set; }

    /// <summary>
    /// Gets or sets whether a deserialization error during a clone (when <see cref="CloneValues"/> is
    /// <see langword="true"/>) is re-thrown to the caller. Default: <see langword="true"/> (throw).
    /// Set to <see langword="false"/> to treat a clone failure as a miss and log at warning level instead.
    /// </summary>
    public bool ShouldThrowOnSerializationError { get; set; } = true;

    /// <summary>
    /// Gets or sets the interval between background maintenance passes that reap physically-expired entries
    /// and enforce capacity limits. Shorter intervals reduce peak memory at the cost of more background CPU.
    /// Default: 250 ms.
    /// </summary>
    public TimeSpan MaintenanceInterval { get; set; } = TimeSpan.FromMilliseconds(250);

    /// <summary>
    /// Gets or sets the maximum number of entries evicted in a single maintenance compaction cycle when the
    /// cache exceeds its capacity caps. Smaller values keep compaction latency predictable; larger values
    /// reclaim memory faster when the cache is well over capacity. The cap applies to live entries only: compaction
    /// first reaps every expired entry, and the maintenance sweep reaps expired entries without a cap. Default: 10.
    /// </summary>
    public int MaxEvictionsPerCompaction { get; set; } = 10;

    /// <summary>
    /// Gets or sets the number of live entries randomly sampled to find the LRU eviction candidate during
    /// each compaction step. A larger sample improves the LRU approximation but increases per-eviction cost.
    /// Default: 5.
    /// </summary>
    public int EvictionSampleSize { get; set; } = 5;
}

internal sealed class InMemoryCacheOptionsValidator : AbstractValidator<InMemoryCacheOptions>
{
    public InMemoryCacheOptionsValidator()
    {
        RuleFor(x => x.KeyPrefix)
            .Cascade(CascadeMode.Stop)
            .NotNull()
            .Must(static prefix => !prefix.Contains('\0', StringComparison.Ordinal))
            .WithMessage("In-memory cache key prefixes must not contain NUL characters.");
        // The configuration binder ignores `required`, so an entry bound without a Duration arrives here with zero.
        RuleFor(x => x.DefaultEntryOptions!.Value.Duration)
            .GreaterThan(TimeSpan.Zero)
            .When(x => x.DefaultEntryOptions.HasValue)
            .OverridePropertyName(
                $"{nameof(InMemoryCacheOptions.DefaultEntryOptions)}.{nameof(CacheEntryOptions.Duration)}"
            )
            .WithMessage(
                "DefaultEntryOptions needs a Duration greater than zero. Without one, every entry written with it expires at once."
            );
        RuleFor(x => x.MaxItems).GreaterThan(0);
        RuleFor(x => x.CapacityPolicy).IsInEnum();
        RuleFor(x => x.CapacityPolicy)
            .Must(static (options, _) => options.MaxItems.HasValue || options.MaxMemorySize.HasValue)
            .When(x => x.CapacityPolicy is InMemoryCacheCapacityPolicy.RejectNewEntries)
            .WithMessage(
                $"'{nameof(InMemoryCacheCapacityPolicy.RejectNewEntries)}' needs '{nameof(InMemoryCacheOptions.MaxItems)}' or "
                    + $"'{nameof(InMemoryCacheOptions.MaxMemorySize)}': without a cap there is nothing to refuse at."
            );
        RuleFor(x => x.MaxMemorySize).GreaterThan(0).When(x => x.MaxMemorySize.HasValue);
        RuleFor(x => x.MaxEntrySize).GreaterThan(0).When(x => x.MaxEntrySize.HasValue);
        RuleFor(x => x.MaxEntrySize)
            .LessThanOrEqualTo(x => x.MaxMemorySize)
            .When(x => x.MaxEntrySize.HasValue && x.MaxMemorySize.HasValue);
        RuleFor(x => x.MaintenanceInterval).GreaterThan(TimeSpan.Zero);
        RuleFor(x => x.MaxEvictionsPerCompaction).GreaterThan(0);
        RuleFor(x => x.EvictionSampleSize).GreaterThan(0);
    }
}
