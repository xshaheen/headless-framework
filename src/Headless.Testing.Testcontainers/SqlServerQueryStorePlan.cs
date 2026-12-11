// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Testing.Testcontainers;

/// <summary>One statement a SQL Server database's Query Store captured, with one plan it ran under.</summary>
/// <param name="QueryText">The statement text, from its first keyword, prefixed with any parameter declarations.</param>
/// <param name="Plan">The compiled showplan XML.</param>
[PublicAPI]
public sealed record SqlServerQueryStorePlan(string QueryText, string Plan);
