// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;
using Headless.Checks;
using Headless.ConfigurationSchema;

namespace Headless.Hosting;

/// <summary>
/// The development-only rules an application accepts outside <c>Development</c> and <c>Test</c>. Configure it with
/// <c>services.ConfigureDevelopmentOnlyRules(options =&gt; options.AllowOutsideDevelopment(DevelopmentOnlyRules.FencingInMemory))</c>
/// or bind it from configuration.
/// </summary>
/// <remarks>
/// The list applies to the whole host, in every environment the configuration reaches. Allow a rule in an
/// environment-specific source, such as <c>appsettings.Staging.json</c>, so it is not allowed in Production too.
/// </remarks>
[PublicAPI]
[ConfigurationSchema(SectionPath)]
public sealed class DevelopmentOnlyRuleOptions
{
    /// <summary>The canonical configuration section path (<c>Headless:DevelopmentOnly</c>).</summary>
    public const string SectionPath = "Headless:DevelopmentOnly";

    /// <summary>
    /// The IDs from <see cref="DevelopmentOnlyRules" /> that never fail a start, compared ordinally. An ID no
    /// registered rule uses is ignored, so one configuration can serve hosts that register different providers.
    /// Default: empty.
    /// </summary>
    public List<string> AllowedRules { get; set; } = [];

    /// <summary>Accepts <paramref name="ruleId" /> outside <c>Development</c> and <c>Test</c>.</summary>
    /// <param name="ruleId">A rule ID, such as <see cref="DevelopmentOnlyRules.DistributedLocksInMemory" />.</param>
    /// <returns>The same options, for chaining.</returns>
    /// <exception cref="ArgumentException"><paramref name="ruleId" /> is null, empty, or whitespace.</exception>
    public DevelopmentOnlyRuleOptions AllowOutsideDevelopment(string ruleId)
    {
        Argument.IsNotNullOrWhiteSpace(ruleId);

        if (!AllowedRules.Contains(ruleId, StringComparer.Ordinal))
        {
            AllowedRules.Add(ruleId);
        }

        return this;
    }
}

internal sealed class DevelopmentOnlyRuleOptionsValidator : AbstractValidator<DevelopmentOnlyRuleOptions>
{
    public DevelopmentOnlyRuleOptionsValidator()
    {
        RuleFor(x => x.AllowedRules).NotNull();
        RuleForEach(x => x.AllowedRules).NotEmpty();
    }
}
