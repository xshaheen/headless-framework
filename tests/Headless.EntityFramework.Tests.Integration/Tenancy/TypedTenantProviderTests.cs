// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests.Tenancy;

[CollectionDefinition]
public sealed class PostgreSqlTypedTenantCollection : ICollectionFixture<PostgreSqlTypedTenantFixture>;

[CollectionDefinition]
public sealed class SqlServerTypedTenantCollection : ICollectionFixture<SqlServerTypedTenantFixture>;

public sealed class PostgreSqlTypedTenantFixture() : TypedTenantFixture(TenantDatabaseProvider.PostgreSql);

public sealed class SqlServerTypedTenantFixture() : TypedTenantFixture(TenantDatabaseProvider.SqlServer);

[Collection<PostgreSqlTypedTenantCollection>]
public sealed class PostgreSqlTypedTenantConformanceTests(PostgreSqlTypedTenantFixture fixture)
    : TypedTenantConformanceTests<PostgreSqlTypedTenantFixture>(fixture);

[Collection<SqlServerTypedTenantCollection>]
public sealed class SqlServerTypedTenantConformanceTests(SqlServerTypedTenantFixture fixture)
    : TypedTenantConformanceTests<SqlServerTypedTenantFixture>(fixture);
