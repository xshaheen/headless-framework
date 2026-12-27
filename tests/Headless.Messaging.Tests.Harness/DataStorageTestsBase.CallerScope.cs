// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Transactions;
using Headless.Messaging;
using Headless.Messaging.Persistence;
using Tests.Guarantees;

namespace Tests;

public abstract partial class DataStorageTestsBase
{
    [Guarantee("MSG-STORE-06")]
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_keep_a_row_and_its_state_when_a_callers_transaction_scope_rolls_back(bool published)
    {
        if (!Capabilities.SupportsMonitoringApi)
        {
            Assert.Skip("Storage does not expose the monitoring API needed to read the row back");
        }

        // given
        var storage = GetStorage();
        MediumMessage stored;

        // when
        using (new TransactionScope(TransactionScopeAsyncFlowOption.Enabled))
        {
            stored = await _StoreMessageAsync(storage, published, "caller-scope");
            (await _ChangeMessageStateAsync(storage, published, stored, StatusName.Succeeded)).Should().BeTrue();
            (await _GetPersistedMessageAsync(storage, published, stored.StorageId)).Should().NotBeNull();
        }

        // then
        var persisted = await _GetPersistedMessageAsync(storage, published, stored.StorageId);
        persisted.Should().NotBeNull();
        persisted!.StatusName.Should().Be(StatusName.Succeeded);
    }
}
