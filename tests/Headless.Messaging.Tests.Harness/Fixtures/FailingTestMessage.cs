// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging;

namespace Tests.Fixtures;

/// <summary>Dedicated failing-path message so the harness can bind a separate topic without remapping TestMessage.</summary>
public sealed record FailingTestMessage
{
    public static readonly SignalTopic<FailingTestMessage> Topic = new("failing-message");

    public required string Id { get; init; }

    public required string Name { get; init; }
}
