// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Testing.Testcontainers;

namespace Tests;

[CollectionDefinition(DisableParallelization = true)]
public sealed class PostgreSqlAuditLogFixture
    : HeadlessPostgreSqlFixture,
        ICollectionFixture<PostgreSqlAuditLogFixture>;
