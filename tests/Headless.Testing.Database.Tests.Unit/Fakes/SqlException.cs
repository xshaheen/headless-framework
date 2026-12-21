// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;

namespace Microsoft.Data.SqlClient;

// Minimal test fake matching the runtime type name and Number property inspected by DatabaseResetSupport.
internal sealed class SqlException(int number) : DbException($"SQL error {number}")
{
    public int Number { get; } = number;
}
