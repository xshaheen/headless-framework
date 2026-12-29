// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Jobs.Internal;

/// <summary>Bounds shared by the claim and sweep paths.</summary>
internal static class JobsClaimDefaults
{
    /// <summary>The most rows one claim or bounded sweep pass takes.</summary>
    public const int MaxClaimBatchSize = 100;
}
