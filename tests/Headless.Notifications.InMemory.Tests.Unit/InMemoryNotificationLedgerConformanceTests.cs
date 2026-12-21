// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

public sealed class InMemoryNotificationLedgerConformanceTests()
    : NotificationLedgerConformanceTests<InMemoryNotificationLedgerFixture>(new InMemoryNotificationLedgerFixture());
