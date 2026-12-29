// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.Extensions.DependencyInjection;

namespace Headless.Hosting;

/// <summary>
/// Collects the development-only rules declared on one <see cref="IServiceCollection" />, with that collection, so a
/// rule whose trigger depends on the final registrations is judged against them when the host starts.
/// </summary>
/// <remarks>
/// The first declaration of an ID wins, because a provider's setup may run once per named instance and each run
/// declares the same rule.
/// </remarks>
internal sealed class DevelopmentOnlyRuleRegistry(IServiceCollection services)
{
    private readonly List<DevelopmentOnlyRule> _rules = [];
    private readonly Lock _gate = new();

    public IServiceCollection Services { get; } = services;

    public IReadOnlyList<DevelopmentOnlyRule> Rules
    {
        get
        {
            lock (_gate)
            {
                return [.. _rules];
            }
        }
    }

    public void Add(DevelopmentOnlyRule rule)
    {
        lock (_gate)
        {
            if (!_rules.Exists(existing => string.Equals(existing.Id, rule.Id, StringComparison.Ordinal)))
            {
                _rules.Add(rule);
            }
        }
    }
}

internal sealed record DevelopmentOnlyRule(string Id, string Reason, Func<IServiceCollection, bool>? IsTriggered);
