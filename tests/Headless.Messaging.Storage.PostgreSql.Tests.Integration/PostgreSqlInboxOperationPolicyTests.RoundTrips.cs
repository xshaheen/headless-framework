// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging;
using Headless.Messaging.Persistence;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

public sealed partial class PostgreSqlInboxOperationPolicyTests
{
    [Fact]
    public async Task should_admit_a_first_delivery_in_one_command()
    {
        await using var provider = _CreateProvider();
        await provider.ApplyMessagingSchemaAsync(AbortToken);
        var storage = provider.GetRequiredService<IDataStorage>();

        var (commands, message) = await PostgreSqlCommandCounter.CountAsync(() =>
            _AdmitAsync(storage, MessageLane.Bus).AsTask()
        );

        message.InboxGeneration.Should().NotBeNull();
        commands.Should().ContainSingle();
    }

    [Theory]
    [InlineData(10)]
    [InlineData(250)]
    public async Task should_sweep_expired_receipts_with_one_lock_command_and_one_delete_per_chunk(int receipts)
    {
        await using var provider = _CreateProvider();
        await provider.ApplyMessagingSchemaAsync(AbortToken);
        var storage = provider.GetRequiredService<IDataStorage>();
        for (var i = 0; i < receipts; i++)
        {
            await storage.GetInboxOperationsApi().HoldAsync(_Request(Guid.NewGuid(), StatusName.Succeeded), AbortToken);
        }

        await AgeHistoryAsync(provider, TimeSpan.FromDays(100));
        var cutoffs = await storage.GetInboxHistoryRetentionCutoffsAsync(AbortToken);
        (await storage.DeleteExpiredInboxAuditsAsync(cutoffs, receipts, AbortToken)).Should().Be(receipts);

        var (commands, deleted) = await PostgreSqlCommandCounter.CountAsync(() =>
            storage.DeleteExpiredInboxReceiptsAsync(cutoffs, receipts, AbortToken).AsTask()
        );

        deleted.Should().Be(receipts);
        // One discovery query per operation type, then, for each transaction of up to 100 receipts, one command that
        // takes all of its operation locks and one set-based delete.
        commands.Should().HaveCount(Enum.GetValues<MessagingOperationType>().Length + (2 * ((receipts + 99) / 100)));
    }
}
