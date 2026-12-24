// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;

namespace Microsoft.Data.SqlClient;

/// <summary>
/// Stands in for SqlClient's <c>SqlException</c>, which has no public constructor. The fault classifier recognizes the
/// type by its full name and reads its public <c>Number</c>.
/// </summary>
internal sealed class SqlException(int number) : DbException("provider error")
{
    public int Number { get; } = number;
}
