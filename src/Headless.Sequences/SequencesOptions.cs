// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;
using Headless.ConfigurationSchema;

namespace Headless.Sequences;

/// <summary>Configures sequence policies, specifying policies per counter name and a fallback default policy.</summary>
[ConfigurationSchema(SectionPath, ExclusionPaths = ["DefaultPolicy:TimeZone", "Policies:TimeZone"])]
public sealed class SequencesOptions
{
    /// <summary>The canonical configuration section path for sequence options (<c>Headless:Sequences</c>).</summary>
    public const string SectionPath = "Headless:Sequences";

    /// <summary>
    /// Gets or sets the fallback policy for counters not explicitly registered in <see cref="Policies" />.
    /// The default is fast mode with start 1 and step 1.
    /// </summary>
    public SequencePolicy DefaultPolicy { get; set; } = new();

    /// <summary>Gets the per-name policies, keyed by counter name with ordinal comparison.</summary>
    public IDictionary<string, SequencePolicy> Policies { get; } =
        new Dictionary<string, SequencePolicy>(StringComparer.Ordinal);

    /// <summary>
    /// Gets or sets the most counter keys one host holds a reserved block for, across every name with a
    /// <see cref="SequencePolicy.BlockSize" /> above 1; at least 1. The default is 10,000.
    /// </summary>
    /// <remarks>
    /// A key past the bound drops the least recently used tenth of the held blocks. Their unused values become gaps,
    /// and each dropped key reserves a fresh block on its next call.
    /// </remarks>
    public int MaxCachedBlocks { get; set; } = 10_000;

    internal SequencePolicy GetPolicy(string name)
    {
        return Policies.TryGetValue(name, out var policy) ? policy : DefaultPolicy;
    }
}

internal sealed class SequencesOptionsValidator : AbstractValidator<SequencesOptions>
{
    public SequencesOptionsValidator()
    {
        RuleFor(x => x.DefaultPolicy).NotNull().SetValidator(new SequencePolicyValidator());
        RuleFor(x => x.MaxCachedBlocks).GreaterThan(0);

        RuleForEach(x => x.Policies)
            .ChildRules(entry =>
            {
                entry
                    .RuleFor(x => x.Key)
                    .NotEmpty()
                    .Must(static name => !string.IsNullOrWhiteSpace(name))
                    .WithMessage("A sequence name must not be blank.")
                    .Must(SequenceKeyText.IsPortable)
                    .WithMessage(
                        "A sequence name must not start or end with whitespace, or contain a NUL character or an "
                            + "unpaired UTF-16 surrogate: some provider would store or compare it differently."
                    )
                    .MaximumLength(SequenceFieldLimits.NameMaxLength);

                entry.RuleFor(x => x.Value).NotNull().SetValidator(new SequencePolicyValidator());
            });
    }

    private sealed class SequencePolicyValidator : AbstractValidator<SequencePolicy>
    {
        public SequencePolicyValidator()
        {
            RuleFor(x => x.Step).GreaterThan(0);
            RuleFor(x => x.Start)
                .Must(static (policy, start) => policy.Step <= 0 || (Int128)start - policy.Step >= long.MinValue)
                .When(static x => x.Mode == SequenceMode.Reported)
                .WithMessage(
                    "A reported counter starts one Step below Start, so Start - Step must not fall below "
                        + "Int64.MinValue."
                );
            RuleFor(x => x.Mode).IsInEnum();
            RuleFor(x => x.BlockSize).GreaterThan(0);
            RuleFor(x => x.BlockSize)
                .Equal(1)
                .When(static x => x.Mode != SequenceMode.Fast)
                .WithMessage(
                    "Only a fast-mode sequence can reserve values in blocks: a gap-free or reported counter takes each "
                        + "value inside the caller's unit of work, so its BlockSize must be 1."
                );
            RuleFor(x => x.Reset).IsInEnum();
            RuleFor(x => x.FiscalYearStartMonth).InclusiveBetween(1, 12);
            RuleFor(x => x.TimeZone).NotNull();
            RuleFor(x => x.Format)
                .Must(
                    static (policy, format, context) =>
                    {
                        if (format is null || SequenceNumberFormat.TryValidate(format, policy.Reset, out var error))
                        {
                            return true;
                        }

                        context.MessageFormatter.AppendArgument("FormatError", error);

                        return false;
                    }
                )
                .WithMessage("{FormatError}");
        }
    }
}
