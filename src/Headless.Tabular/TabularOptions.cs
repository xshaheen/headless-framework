// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;

namespace Headless.Tabular;

/// <summary>Host-wide options for Headless tabular format guards and reading limits.</summary>
public sealed class TabularOptions
{
    /// <summary>Default per-open limits enforced on CSV and <c>.xlsx</c> reads.</summary>
    public TabularLimitsOptions Limits { get; set; } = new();
}

internal sealed class TabularLimitsOptionsValidator : AbstractValidator<TabularLimitsOptions>
{
    public static TabularLimitsOptionsValidator Instance { get; } = new();

    public TabularLimitsOptionsValidator()
    {
        RuleFor(x => x.MaxBytes).GreaterThan(0);
        RuleFor(x => x.MaxRows).GreaterThan(0);
        RuleFor(x => x.MaxColumns).GreaterThan(0).LessThanOrEqualTo(16_384);
        RuleFor(x => x.MaxRecordLength).GreaterThan(0);
        RuleFor(x => x.MaxFieldLength).GreaterThan(0);
        RuleFor(x => x.MaxRetainedBytes).GreaterThan(0);
        RuleFor(x => x.Zip).NotNull();
        When(
            x => x.Zip is not null,
            () =>
            {
                RuleFor(x => x.Zip.MaxEntries).GreaterThan(0);
                RuleFor(x => x.Zip.MaxCentralDirectoryBytes).GreaterThan(0);
                RuleFor(x => x.Zip.MaxUncompressedBytes).GreaterThan(0);
                RuleFor(x => x.Zip.MaxCompressionRatio)
                    .Must(static ratio => double.IsFinite(ratio) && ratio > 1.0)
                    .WithMessage("'{PropertyName}' must be a finite number greater than 1.");
                RuleFor(x => x.Zip.RatioThresholdBytes).GreaterThanOrEqualTo(0);
            }
        );
    }

    public static void ValidateOrThrow(TabularLimitsOptions? limits, string paramName)
    {
        if (limits is null)
        {
            return;
        }

        var result = Instance.Validate(limits);
        if (result.IsValid)
        {
            return;
        }

        var message = string.Join(' ', result.Errors.Select(static e => e.ErrorMessage));
        throw new ArgumentException(message, paramName);
    }
}

internal sealed class TabularOptionsValidator : AbstractValidator<TabularOptions>
{
    public TabularOptionsValidator()
    {
        RuleFor(x => x.Limits).NotNull().SetValidator(TabularLimitsOptionsValidator.Instance);
    }
}
