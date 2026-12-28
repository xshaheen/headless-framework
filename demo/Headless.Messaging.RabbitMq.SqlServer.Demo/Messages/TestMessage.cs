using Headless.Messaging;

namespace Demo.Messages;

/// <summary>Sent on its own through <see cref="IBus"/>, and not tied to any database write.</summary>
public sealed record TestMessage(string Text)
{
    public static readonly SignalTopic<TestMessage> Topic = new("sample.rabbitmq.sqlserver.test");
}
