// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging;
using Headless.Primitives;

namespace Demo;

public sealed class CustomConsumerMiddleware : IConsumeMiddleware<ConsumeContext>
{
    public async ValueTask<Result> InvokeAsync(ConsumeContext context, Func<ValueTask<Result>> next)
    {
        try
        {
            return await next();
        }
        catch (Exception ex) when (ex.InnerException is TimeoutException)
        {
            throw new TimeoutException("Http request timeout", ex);
        }
    }
}
