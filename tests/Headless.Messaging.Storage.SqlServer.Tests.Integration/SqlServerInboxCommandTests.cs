// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging;
using Microsoft.EntityFrameworkCore;

namespace Tests;

[Collection<SqlServerInboxCollection>]
public sealed class SqlServerInboxCommandTests(SqlServerTestFixture fixture) : InboxCommandConformanceTests
{
    private static readonly string _RawSchema = $"inbox_command_raw_{Guid.NewGuid():N}";
    private static readonly string _EntityFrameworkSchema = $"inbox_command_ef_{Guid.NewGuid():N}";

    protected override void ConfigureContext(DbContextOptionsBuilder options) =>
        options.UseSqlServer(fixture.ConnectionString);

    protected override void ConfigureRawStorage(MessagingSetupBuilder setup, bool transactionalInbox)
    {
        setup.ConfigureStorage(storage => storage.Schema = _RawSchema);
        setup.UseSqlServer(options =>
        {
            options.ConnectionString = fixture.ConnectionString;
            options.EnableTransactionalInbox = transactionalInbox;
        });
    }

    protected override void ConfigureEntityFrameworkStorage(MessagingSetupBuilder setup)
    {
        setup.ConfigureStorage(storage => storage.Schema = _EntityFrameworkSchema);
        setup.UseSqlServerEntityFramework<InboxCommandDbContext>();
    }

    protected override string CreateEffectsTableSql =>
        "IF OBJECT_ID(N'InboxCommandEffects', N'U') IS NULL CREATE TABLE [InboxCommandEffects] ([Id] uniqueidentifier PRIMARY KEY);";
}
