// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;
using Headless.Checks;
using Headless.ConfigurationSchema;

namespace Headless.Hosting;

/// <summary>
/// The production guard rules an application accepts in Production. Configure it with
/// <c>services.ConfigureProductionGuard(options =&gt; options.AllowInProduction(ProductionGuardRules.FencingInMemory))</c>
/// or bind it from configuration.
/// </summary>
[PublicAPI]
[ConfigurationSchema(SectionPath)]
public sealed class ProductionGuardOptions
{
    /// <summary>The canonical configuration section path for production guard options (<c>ProductionGuard</c>).</summary>
    public const string SectionPath = "ProductionGuard";

    /// <summary>
    /// The IDs from <see cref="ProductionGuardRules" /> that never fail a Production start, compared ordinally. An ID no
    /// registered rule uses is ignored, so one configuration can serve hosts that register different providers.
    /// Default: empty.
    /// </summary>
    public List<string> AllowedRules { get; set; } = [];

    /// <summary>Accepts <paramref name="ruleId" /> in Production.</summary>
    /// <param name="ruleId">A rule ID, such as <see cref="ProductionGuardRules.DistributedLocksInMemory" />.</param>
    /// <returns>The same options, for chaining.</returns>
    /// <exception cref="ArgumentException"><paramref name="ruleId" /> is null, empty, or whitespace.</exception>
    public ProductionGuardOptions AllowInProduction(string ruleId)
    {
        Argument.IsNotNullOrWhiteSpace(ruleId);

        if (!AllowedRules.Contains(ruleId, StringComparer.Ordinal))
        {
            AllowedRules.Add(ruleId);
        }

        return this;
    }
}

internal sealed class ProductionGuardOptionsValidator : AbstractValidator<ProductionGuardOptions>
{
    public ProductionGuardOptionsValidator()
    {
        RuleFor(x => x.AllowedRules).NotNull();
        RuleForEach(x => x.AllowedRules).NotEmpty();
    }
}
