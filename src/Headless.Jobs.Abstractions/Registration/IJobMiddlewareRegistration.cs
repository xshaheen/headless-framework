// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Jobs;

internal interface IJobMiddlewareRegistration
{
    string Identity { get; }
    string? Function { get; }
    int Priority { get; }
}

internal sealed record JobScheduleMiddlewareRegistration(
    string Identity,
    string? Function,
    int Priority,
    JobScheduleMiddlewareDispatch Dispatch
) : IJobMiddlewareRegistration;

internal sealed record JobExecuteMiddlewareRegistration(
    string Identity,
    string? Function,
    int Priority,
    JobExecuteMiddlewareDispatch Dispatch
) : IJobMiddlewareRegistration;
