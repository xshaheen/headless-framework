// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Runtime.CompilerServices;
using Headless.UnitOfWork.Internal;
using Microsoft.Data.Sqlite;

namespace Headless.Sql.Sqlite.Internal;

/// <summary>
/// Registers a reflection-free <see cref="SqliteException" /> error-code reader with
/// <see cref="SqliteTransientFaults" /> so Native AOT builds classify SQLite busy/locked faults without reflection.
/// </summary>
internal static class SqliteUnitOfWorkFaultInspector
{
#pragma warning disable CA2255 // Intentional library module initializer: registers reflection-free SqliteException reader with Headless.UnitOfWork for Native AOT.
    [ModuleInitializer]
#pragma warning restore CA2255
    internal static void Initialize()
    {
        SqliteTransientFaults.RegisterErrorCodeReader(static exception =>
            exception is SqliteException sqliteException ? sqliteException.SqliteErrorCode : null
        );
    }
}
