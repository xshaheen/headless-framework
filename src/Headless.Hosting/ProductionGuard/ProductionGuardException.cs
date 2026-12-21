// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Headless.Hosting;

/// <summary>
/// Thrown when a host whose environment is <c>Production</c> starts, or runs a verb such as <c>check</c> or
/// <c>describe</c>, while production guard rules it has not acknowledged are triggered. Every such rule is reported in
/// one throw.
/// </summary>
[PublicAPI]
public sealed class ProductionGuardException(string message, IReadOnlyList<string> ruleIds)
    : InvalidOperationException(message)
{
    /// <summary>The IDs of the triggered rules the application did not acknowledge, in declaration order.</summary>
    public IReadOnlyList<string> RuleIds { get; } = Argument.IsNotNull(ruleIds);
}
