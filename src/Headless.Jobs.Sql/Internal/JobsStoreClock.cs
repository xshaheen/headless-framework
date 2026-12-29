// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Sql;

namespace Headless.Jobs.Internal;

/// <summary>The store's current-statement clock, the one instant every node agrees on.</summary>
internal static class JobsStoreClock
{
    public static async Task<DateTimeOffset> GetStatementUtcNowAsync(
        this JobsSession session,
        CancellationToken cancellationToken
    )
    {
        await using var command = session.Command($"SELECT {SqlDialectTokens.Now}");

        return await command
            .ReadFirstAsync(static reader => reader.GetFieldValue<DateTimeOffset>(0), cancellationToken)
            .ConfigureAwait(false);
    }
}
