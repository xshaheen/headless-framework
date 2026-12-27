// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Headless.Hosting;

/// <summary>
/// Thrown when a host whose environment is neither <c>Development</c> nor <c>Test</c> starts, or runs a verb such as
/// <c>check</c> or <c>describe</c>, while development-only rules it has not allowed are triggered. Every such rule is
/// reported in one throw.
/// </summary>
[PublicAPI]
public sealed class DevelopmentOnlyRuleException(string message, IReadOnlyList<string> ruleIds)
    : InvalidOperationException(message)
{
    /// <summary>The IDs of the triggered rules the application did not allow, in declaration order.</summary>
    public IReadOnlyList<string> RuleIds { get; } = Argument.IsNotNull(ruleIds);
}
