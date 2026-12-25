// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Azure.Messaging.ServiceBus;
using Headless.Testing.Tests;

namespace Tests;

/// <summary>
/// The rule the dead-letter drain counts copies by. The emulator hands one message out twice too rarely to test against
/// it, so these tests build the received messages and need no broker.
/// </summary>
public sealed class AzureServiceBusDeliveryJournalTests : TestBase
{
    private readonly string _queueName = $"queue-{Guid.NewGuid():N}";

    [Fact]
    public void should_count_a_dead_letter_once_when_the_broker_hands_out_one_sequence_number_twice()
    {
        AzureServiceBusDeliveryJournal.RecordDeadLetterTaken(_queueName, _DeadLetter(2)).Should().BeTrue();
        AzureServiceBusDeliveryJournal.RecordDeadLetterTaken(_queueName, _DeadLetter(2)).Should().BeFalse();

        AzureServiceBusDeliveryJournal
            .Describe(_queueName)
            .Should()
            .Contain("dead-letter taken: MessageId=poisoned SequenceNumber=2")
            .And.Contain("dead-letter handed out again: MessageId=poisoned SequenceNumber=2");
    }

    [Fact]
    public void should_count_both_dead_letters_when_one_message_id_has_two_sequence_numbers()
    {
        AzureServiceBusDeliveryJournal.RecordDeadLetterTaken(_queueName, _DeadLetter(2)).Should().BeTrue();
        AzureServiceBusDeliveryJournal.RecordDeadLetterTaken(_queueName, _DeadLetter(3)).Should().BeTrue();
    }

    [Fact]
    public void should_count_both_dead_letters_when_two_queues_use_one_sequence_number()
    {
        AzureServiceBusDeliveryJournal.RecordDeadLetterTaken(_queueName, _DeadLetter(2)).Should().BeTrue();
        AzureServiceBusDeliveryJournal.RecordDeadLetterTaken($"{_queueName}-other", _DeadLetter(2)).Should().BeTrue();
    }

    private static ServiceBusReceivedMessage _DeadLetter(long sequenceNumber)
    {
        return ServiceBusModelFactory.ServiceBusReceivedMessage(
            messageId: "poisoned",
            lockTokenGuid: Guid.NewGuid(),
            sequenceNumber: sequenceNumber
        );
    }
}
