// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;

namespace Headless.Tabular;

/// <summary>Host-wide options for Headless tabular format guards and reading limits.</summary>
[PublicAPI]
public sealed class TabularOptions
{
    /// <summary>Default per-open limits enforced on CSV and <c>.xlsx</c> reads.</summary>
    public TabularLimitsOptions Limits { get; set; } = new();
}

internal sealed class TabularOptionsValidator : AbstractValidator<TabularOptions>
{
    public TabularOptionsValidator()
    {
        RuleFor(x => x.Limits).NotNull();
        When(
            x => x.Limits is not null,
            () =>
            {
                RuleFor(x => x.Limits.MaxBytes).GreaterThan(0);
                RuleFor(x => x.Limits.MaxRows).GreaterThan(0);
                RuleFor(x => x.Limits.MaxColumns).GreaterThan(0).LessThanOrEqualTo(16_384);
                RuleFor(x => x.Limits.MaxRecordLength).GreaterThan(0);
                RuleFor(x => x.Limits.Zip).NotNull();
                When(
                    x => x.Limits.Zip is not null,
                    () =>
                    {
                        RuleFor(x => x.Limits.Zip.MaxEntries).GreaterThan(0);
                        RuleFor(x => x.Limits.Zip.MaxCentralDirectoryBytes).GreaterThan(0);
                        RuleFor(x => x.Limits.Zip.MaxUncompressedBytes).GreaterThan(0);
                        RuleFor(x => x.Limits.Zip.MaxCompressionRatio).GreaterThan(1.0);
                        RuleFor(x => x.Limits.Zip.RatioThresholdBytes).GreaterThanOrEqualTo(0);
                    }
                );
            }
        );
    }
}
