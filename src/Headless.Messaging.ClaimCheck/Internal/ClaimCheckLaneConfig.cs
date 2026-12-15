// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging.Transport;

namespace Headless.Messaging.ClaimCheck.Internal;

/// <summary>
/// The provider config a <c>ClaimCheck(thresholdBytes)</c> call puts on a route. A record, so two modules that declare
/// the same contract with the same threshold merge, and different thresholds conflict when the registry freezes.
/// </summary>
internal sealed record ClaimCheckLaneConfig(int ThresholdBytes) : IMessageClaimCheckContract;
