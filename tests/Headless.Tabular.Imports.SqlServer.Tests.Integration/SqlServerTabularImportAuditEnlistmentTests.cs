// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Xunit;

namespace Tests;

[Collection<SqlServerTabularFixture>]
public sealed class SqlServerTabularImportAuditEnlistmentTests(SqlServerTabularFixture fixture)
    : TabularImportAuditEnlistmentTests<SqlServerTabularFixture>(fixture);
