using Headless.Primitives;
using Headless.Reliability;

namespace Headless.Jobs.Api.Demo;

public sealed record WebApiHelloRequest(string Message);

[Job("webapi-demo.hello-world", FailurePolicy = typeof(NoRetryFailurePolicy))]
public sealed class HelloWorldJob : IJob<WebApiHelloRequest>
{
    public ValueTask<Result> ExecuteAsync(JobContext<WebApiHelloRequest> context, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Console.WriteLine($"[WebApi] {context.Request.Message} Id={context.Id}, ScheduledFor={context.ScheduledFor:O}");
        return ValueTask.FromResult(Result.Success);
    }
}
