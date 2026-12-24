// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Coordination;

/// <summary>
/// Names the <see cref="TimeProvider"/> that membership measures real elapsed time on: the self-fence, beat pacing,
/// the bound on each beat, the registration back-off, and the bounded leave on stop.
/// </summary>
/// <remarks>
/// The store classifies a node dead on its own clock once <see cref="CoordinationOptions.DeadThreshold"/> of real time
/// passes without an accepted beat, so the node's side of that deadline must pass in real time too. On the registered
/// app clock, a test that freezes a <c>FakeTimeProvider</c> would leave a silent node acting as a member after its peers
/// reclaimed its work, and one that advances it would fence a node whose beats the store still accepts. Coordination
/// registers <see cref="TimeProvider.System"/> under this key; only this repository's tests replace it.
/// </remarks>
internal static class CoordinationRealTimeClock
{
    public const string ServiceKey = "Headless:Coordination:RealTimeClock";
}
