// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Jobs;

/// <summary>The outcome of one fan-out branch, as the join step reads it.</summary>
/// <param name="Id">Identifier of the branch's time job.</param>
/// <param name="Function">The registered function name the branch ran.</param>
/// <param name="Status">The branch's status when it was read.</param>
[PublicAPI]
public sealed record JobJoinBranch(Guid Id, string Function, JobStatus Status);
