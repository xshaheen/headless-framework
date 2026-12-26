// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging;

namespace Tests.Fixtures;

/// <summary>Simple test message for transport tests.</summary>
public sealed record TestMessage
{
    public static readonly CommittedTopic<TestMessage> Topic = new("test-message");

    public required string Id { get; init; }

    public required string Name { get; init; }

    public string? Payload { get; init; }
}
