// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

[Collection<PostgreSqlEncryptionFixture>]
public sealed class PostgreSqlEncryptionConformanceTests(PostgreSqlEncryptionFixture fixture)
    : EncryptionConformanceTests<PostgreSqlEncryptionFixture>(fixture);
