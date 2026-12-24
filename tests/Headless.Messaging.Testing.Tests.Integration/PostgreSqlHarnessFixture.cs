// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Testing.Testcontainers;

namespace Tests;

/// <summary>
/// A PostgreSQL database of its own for the harness suites. Each test derives a further database from it, because a
/// relational store keeps its rows across harnesses and a row one test left in flight would hold the next test's reset.
/// </summary>
[UsedImplicitly]
[CollectionDefinition]
public sealed class PostgreSqlHarnessFixture : HeadlessPostgreSqlFixture, ICollectionFixture<PostgreSqlHarnessFixture>;
