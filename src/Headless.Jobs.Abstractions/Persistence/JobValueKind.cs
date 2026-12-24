// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Jobs;

/// <summary>Distinguishes immutable step results, per-job checkpoints, and consumed wait signals in <c>JobValues</c>.</summary>
[PublicAPI]
public enum JobValueKind
{
    /// <summary>An immutable workflow step output persisted only on a fresh fenced <c>Succeeded</c>/<c>DueDone</c> transition.</summary>
    StepResult = 0,

    /// <summary>A replaceable per-job checkpoint written in its own fenced transaction and cleared on completion.</summary>
    Checkpoint = 1,

    /// <summary>An immutable signal payload consumed by a workflow wait node.</summary>
    Signal = 2,
}
