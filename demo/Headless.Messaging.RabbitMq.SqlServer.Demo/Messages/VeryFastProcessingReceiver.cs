using Headless.Messaging;
using Headless.Primitives;

namespace Demo.Messages;

[BusConsumer("rabbitmq-sqlserver.fast-processing")]
public class VeryFastProcessingReceiver(ILogger<VeryFastProcessingReceiver> logger) : IConsume<TestMessage>
{
    public async ValueTask<Result> ConsumeAsync(
        ConsumeContext<TestMessage> context,
        CancellationToken cancellationToken
    )
    {
        if (logger.IsEnabled(LogLevel.Information))
        {
            logger.LogInformation(
                "Starting FAST processing handler {DateTime}: {MessageText}",
                DateTime.UtcNow,
                context.Message.Text
            );
        }

        await Task.Delay(50, cancellationToken);

        if (logger.IsEnabled(LogLevel.Information))
        {
            logger.LogInformation(
                "Ending   FAST processing handler {DateTime}: {MessageText}",
                DateTime.UtcNow,
                context.Message.Text
            );
        }

        return Result.Success;
    }
}
