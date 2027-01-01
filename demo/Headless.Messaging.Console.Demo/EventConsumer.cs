// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging;
using Headless.Primitives;

namespace Demo;

public record ShowTimeEvent(DateTime Date)
{
    public static readonly SignalTopic<ShowTimeEvent> Topic = new("sample.console.showtime");
}

public sealed record ShowTimeResponse(DateTime Date, string Display)
{
    public static readonly SignalTopic<ShowTimeResponse> Topic = new("sample.console.showtime.response");
}

[BusConsumer("console.showtime")]
public sealed class EventConsumer : IConsume<ShowTimeEvent>
{
    public ValueTask<Result> ConsumeAsync(ConsumeContext<ShowTimeEvent> context, CancellationToken cancellationToken)
    {
        Console.WriteLine(context.Message.Date);
        context.SetResponse(new ShowTimeResponse(context.Message.Date, context.Message.Date.ToString("O")));
        return ValueTask.FromResult(Result.Success);
    }
}

[BusConsumer("console.showtime-response")]
public sealed class ShowTimeResponseConsumer : IConsume<ShowTimeResponse>
{
    public ValueTask<Result> ConsumeAsync(ConsumeContext<ShowTimeResponse> context, CancellationToken cancellationToken)
    {
        Console.WriteLine($"Callback response: {context.Message.Display}");
        return ValueTask.FromResult(Result.Success);
    }
}
