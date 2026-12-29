// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using System.Runtime.CompilerServices;
using Headless.UnitOfWork.Internal;
using Microsoft.Data.SqlClient;

namespace Headless.Sql.SqlServer.Internal;

/// <summary>
/// Registers a reflection-free <see cref="SqlException" /> inspector with <see cref="SqlServerTransientFaults" /> so
/// Native AOT builds classify SQL Server transient and in-doubt commit faults without depending on reflection metadata.
/// </summary>
internal static class SqlServerUnitOfWorkFaultInspector
{
#pragma warning disable CA2255 // Intentional library module initializer: registers reflection-free SqlException inspector with Headless.UnitOfWork for Native AOT.
    [ModuleInitializer]
#pragma warning restore CA2255
    internal static void Initialize()
    {
        SqlServerTransientFaults.RegisterInspector(_Inspect);
    }

    private static bool _Inspect(DbException exception, out SqlServerTransientFaults.SqlClientFaultDetails details)
    {
        if (exception is not SqlException sqlException)
        {
            details = default;
            return false;
        }

        var primaryNumber = sqlException.Number;
        var primarySeverity = sqlException.Class;
        var hasTransientNumber = false;
        var hasConnectionFailureError = false;
        var hasInDoubtCommitError = false;
        var anyError = false;

        foreach (SqlError error in sqlException.Errors)
        {
            anyError = true;

            if (SqlServerTransientFaults.IsTransientNumber(error.Number))
            {
                hasTransientNumber = true;
            }

            if (error.Number == 0 && error.Class >= SqlServerTransientFaults.ConnectionClosingSeverity)
            {
                hasConnectionFailureError = true;
            }

            if (
                error.Number == SqlServerTransientFaults.ClientTimeoutErrorNumber
                || error.Class >= SqlServerTransientFaults.ConnectionClosingSeverity
            )
            {
                hasInDoubtCommitError = true;
            }
        }

        if (!anyError)
        {
            if (SqlServerTransientFaults.IsTransientNumber(primaryNumber))
            {
                hasTransientNumber = true;
            }

            if (primaryNumber == 0 && primarySeverity >= SqlServerTransientFaults.ConnectionClosingSeverity)
            {
                hasConnectionFailureError = true;
            }

            if (
                primaryNumber == SqlServerTransientFaults.ClientTimeoutErrorNumber
                || primarySeverity >= SqlServerTransientFaults.ConnectionClosingSeverity
            )
            {
                hasInDoubtCommitError = true;
            }
        }

        details = new SqlServerTransientFaults.SqlClientFaultDetails(
            primaryNumber,
            primarySeverity,
            hasTransientNumber,
            hasConnectionFailureError,
            hasInDoubtCommitError
        );
        return true;
    }
}
