// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging;

namespace Headless.Tabular;

internal static class TabularImportTopics
{
    public static readonly CommittedTopic<TabularImportConfirmArgs> Confirm = new(TabularImportConfirmArgs.QueueName);
}
