// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

[Collection<SqlServerEncryptionFixture>]
public sealed class SqlServerEncryptionConformanceTests(SqlServerEncryptionFixture fixture)
    : EncryptionConformanceTests<SqlServerEncryptionFixture>(fixture);
