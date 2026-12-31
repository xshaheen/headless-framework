// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Xunit;

namespace Tests;

[Collection<PostgreSqlTabularFixture>]
public sealed class PostgreSqlTabularImportAuditEnlistmentTests(PostgreSqlTabularFixture fixture)
    : TabularImportAuditEnlistmentTests<PostgreSqlTabularFixture>(fixture);
