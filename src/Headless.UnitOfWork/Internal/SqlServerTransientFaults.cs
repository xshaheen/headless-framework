// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.ComponentModel;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Net.Sockets;
using System.Reflection;

namespace Headless.UnitOfWork.Internal;

/// <summary>
/// The SQL Server half of <see cref="RelationalTransientFaults" />. SqlClient's <c>SqlException</c> overrides
/// neither <c>DbException.IsTransient</c> nor <see cref="DbException.SqlState" />, so its faults are
/// matched on the error numbers, read by reflection because this package references no driver, over every error
/// the exception carries: <c>Number</c> alone is the first error, and a deadlock or a connection fault is not
/// always reported first. The exception is recognized by its type name, because a SQL Server number means nothing
/// on another driver: MySQL reports a lock-wait timeout as 1205.
/// </summary>
internal static class SqlServerTransientFaults
{
    private const string _SqlClientExceptionTypeName = "Microsoft.Data.SqlClient.SqlException";

    /// <summary>
    /// The SQL Server error numbers a replay may cure: the deadlock victim (1205) and the snapshot update conflict
    /// (3960) the tree delete has always retried, and the transient set EF Core's
    /// <c>SqlServerTransientExceptionDetector</c> replays under <c>EnableRetryOnFailure</c> (release/10.0, the
    /// branch of the pinned <c>Microsoft.EntityFrameworkCore.SqlServer</c>), so an EF block and a raw-ADO block
    /// replay the same faults on the same database. Two of EF's entries are deliberately absent: the client-side
    /// command timeout (-2) can fire after the statement completed on the server, and 203 is transient only when
    /// a <see cref="Win32Exception" /> sits beneath it, which <see cref="IsConnectionFailure(DbException, bool)" /> reads.
    /// </summary>
    // The numbers are copied from EF Core's SqlServerTransientExceptionDetector, (c) .NET Foundation and
    // Contributors, MIT license:
    // https://github.com/dotnet/efcore/blob/release/10.0/src/EFCore.SqlServer/Storage/Internal/SqlServerTransientExceptionDetector.cs
    // That file also documents what each number means. Re-diff against it when the pinned EF Core major changes.
    private static readonly FrozenSet<int> _TransientNumbers = FrozenSet.ToFrozenSet([
        20,
        64,
        121,
        233,
        539,
        601,
        615,
        617,
        669,
        921,
        926,
        927,
        941,
        952,
        982,
        988,
        997,
        1203,
        1204,
        1205,
        1215,
        1216,
        1221,
        1222,
        1232,
        1404,
        1413,
        1421,
        1438,
        1532,
        1533,
        1534,
        1535,
        1807,
        2021,
        2816,
        3429,
        3635,
        3935,
        3941,
        3947,
        3948,
        3950,
        3953,
        3957,
        3960,
        3966,
        3980,
        4060,
        4117,
        4184,
        4221,
        5280,
        5529,
        6292,
        7951,
        8628,
        8645,
        8651,
        9020,
        9515,
        9985,
        10053,
        10054,
        10060,
        10922,
        10928,
        10929,
        10930,
        10936,
        11001,
        11539,
        14355,
        14817,
        14868,
        14906,
        16528,
        16554,
        16555,
        17065,
        17066,
        17067,
        17197,
        17889,
        18401,
        18858,
        19413,
        19416,
        19494,
        20041,
        21503,
        22225,
        22226,
        22335,
        22353,
        22355,
        22358,
        22427,
        22430,
        22491,
        22493,
        22498,
        22754,
        22758,
        22759,
        22760,
        22984,
        25003,
        25738,
        25740,
        30080,
        30085,
        33123,
        35216,
        35218,
        35256,
        35293,
        37202,
        37327,
        39025,
        39108,
        39110,
        39151,
        39152,
        40106,
        40143,
        40189,
        40197,
        40501,
        40540,
        40613,
        40623,
        40642,
        40648,
        40671,
        40675,
        40890,
        40903,
        40918,
        40938,
        41301,
        41302,
        41305,
        41325,
        41339,
        41383,
        41614,
        41619,
        41640,
        41700,
        41701,
        41823,
        41839,
        41840,
        42029,
        42108,
        42109,
        45153,
        45156,
        45157,
        45161,
        45179,
        45182,
        45319,
        45547,
        47132,
        47137,
        47139,
        49510,
        49802,
        49918,
        49919,
        49920,
        49977,
        49983,
        // Raised by SqlTransactionLock from sp_getapplock return codes -1 (timeout) and -3 (deadlock victim),
        // which SQL Server reports by return code without raising native errors 1222 / 1205.
        SqlErrorCodes.SqlServer.ApplicationLockTimeout,
        SqlErrorCodes.SqlServer.ApplicationLockDeadlockVictim,
    ]);

    // Reflection runs only on the fault path, but a fault under load is exactly when a per-call GetProperty
    // would hurt, so the lookups are cached per exception (and per error) type.
    private static readonly ConcurrentDictionary<Type, PropertyInfo?> _ErrorsProperties = new();
    private static readonly ConcurrentDictionary<Type, PropertyInfo?> _NumberProperties = new();
    private static readonly ConcurrentDictionary<Type, PropertyInfo?> _ClassProperties = new();

    // SqlClient raises its own connection-layer failures, with no server error behind them, as number 0.
    private const int _ClientConnectionErrorNumber = 0;

    // Client-side command timeout: the commit may already have landed on the server before the reply timed out.
    internal const int ClientTimeoutErrorNumber = -2;

    // From severity 20 up, SQL Server and SqlClient close the connection: the error ended the session, not a statement.
    internal const byte ConnectionClosingSeverity = 20;

    internal delegate bool SqlClientExceptionInspector(DbException exception, out SqlClientFaultDetails details);

    internal readonly record struct SqlClientFaultDetails(
        int PrimaryNumber,
        byte PrimarySeverity,
        bool HasTransientNumber,
        bool HasConnectionFailureError,
        bool HasInDoubtCommitError
    );

    private static SqlClientExceptionInspector? _sqlClientInspector;

    /// <summary>Whether a reflection-free SqlClient inspector has been registered.</summary>
    internal static bool HasRegisteredInspector => Volatile.Read(ref _sqlClientInspector) is not null;

    /// <summary>
    /// Registers a reflection-free <c>Microsoft.Data.SqlClient.SqlException</c> inspector (wired by
    /// <c>Headless.Sql.SqlServer</c> via a module initializer) so Native AOT builds never depend on reflection
    /// metadata for <c>SqlException</c> or <c>SqlError</c>.
    /// </summary>
    internal static void RegisterInspector(SqlClientExceptionInspector inspector)
    {
        Volatile.Write(ref _sqlClientInspector, inspector);
    }

    // The operating system's codes for a server that cannot be reached or did not answer. ERROR_FILE_NOT_FOUND (2), a
    // missing named pipe, is left out because it does not tell a stopped server from a wrong instance name.
    private static readonly FrozenSet<int> _UnreachableServerCodes = FrozenSet.ToFrozenSet([
        53, // ERROR_BAD_NETPATH
        203, // ERROR_ENVVAR_NOT_FOUND: says nothing about the server, but EF Core replays it as a lost connection too
        258, // WAIT_TIMEOUT
        (int)SocketError.NetworkUnreachable,
        (int)SocketError.ConnectionRefused,
        (int)SocketError.HostDown,
        (int)SocketError.HostUnreachable,
    ]);

    /// <summary>
    /// Whether <paramref name="exception" /> reports a broken or unreachable connection, which a fresh connection
    /// may cure: SqlClient reports a refused connection, a failed pre-login handshake, and a connection terminated
    /// mid-read as error number 0 at a connection-closing severity, usually over the <see cref="IOException" /> or
    /// <see cref="SocketException" /> that caused it, and none of those carries a number in the transient set. An
    /// error number 0 below that severity is a client-side failure of the statement, not of the connection, so it
    /// stays permanent. When the operating system reported the failure, SqlClient raises its code over a
    /// <see cref="Win32Exception" /> instead, whatever the code means, so only a code that says the server cannot be
    /// reached or did not answer counts: a rejected server certificate has the same shape. The severity tells an
    /// unanswered connect from a command timeout, which carries the same cause at severity 11. Whether a replay is
    /// safe is not decided here: the transaction a dropped connection held is rolled back by the server, and every
    /// replayer refuses to replay once the commit started.
    /// </summary>
    /// <param name="exception">The driver's exception.</param>
    /// <param name="nativeNetworkLayer">
    /// Whether SqlClient ran on its native network layer, which exists on Windows only. Elsewhere its managed layer
    /// puts a <see cref="Win32Exception" /> beneath an error in two cases: the connect got no answer, or the server
    /// closed the connection. For the second it reports the last error code the thread recorded, which any earlier
    /// call may have left there, so every code counts. A rejected certificate carries an
    /// <see cref="System.Security.Authentication.AuthenticationException" /> there.
    /// </param>
    public static bool IsConnectionFailure(DbException exception, bool nativeNetworkLayer)
    {
        for (Exception? current = exception.InnerException; current is not null; current = current.InnerException)
        {
            if (current is IOException or SocketException)
            {
                return true;
            }
        }

        var hasTypedInspection = _TryInspectSqlClient(exception, out var inspected);
        var exceptionSeverity = hasTypedInspection ? inspected.PrimarySeverity : _ReadClass(exception);

        if (
            exceptionSeverity >= ConnectionClosingSeverity
            && exception.InnerException is Win32Exception cause
            && (!nativeNetworkLayer || _UnreachableServerCodes.Contains(cause.NativeErrorCode))
        )
        {
            return true;
        }

        if (hasTypedInspection)
        {
            return inspected.HasConnectionFailureError;
        }

        var any = false;

        if (
            _ErrorsProperties.GetOrAdd(exception.GetType(), _GetErrorsProperty)?.GetValue(exception)
            is IEnumerable errors
        )
        {
            foreach (var error in errors)
            {
                if (error is null || _ReadNumber(error) is not { } number)
                {
                    continue;
                }

                any = true;

                if (
                    number == _ClientConnectionErrorNumber
                    && (_ReadClass(error) ?? exceptionSeverity) >= ConnectionClosingSeverity
                )
                {
                    return true;
                }
            }
        }

        return !any
            && _ReadNumber(exception) == _ClientConnectionErrorNumber
            && exceptionSeverity >= ConnectionClosingSeverity;
    }

    /// <summary>Whether <paramref name="exception" /> is SqlClient's exception, matched by type name.</summary>
    public static bool IsSqlClientException(DbException exception)
    {
        return string.Equals(exception.GetType().FullName, _SqlClientExceptionTypeName, StringComparison.Ordinal);
    }

    /// <summary>Whether a SQL Server error number is one a replay may cure.</summary>
    public static bool IsTransientNumber(int? number)
    {
        return number is { } value && _TransientNumbers.Contains(value);
    }

    /// <summary>
    /// Whether any error <paramref name="exception" /> carries is a SQL Server error a replay may cure, or the
    /// exception reports a broken or unreachable connection (<see cref="IsConnectionFailure" />). When SqlClient could
    /// not recover a broken session, the last connection attempt decides.
    /// </summary>
    public static bool HasTransientError(DbException exception)
    {
        if (_TryInspectSqlClient(exception, out var inspected))
        {
            if (inspected.HasTransientNumber)
            {
                return true;
            }
        }
        else
        {
            foreach (var number in RelationalFaults.GetSqlServerErrorNumbers(exception))
            {
                if (_TransientNumbers.Contains(number))
                {
                    return true;
                }
            }
        }

        return IsConnectionFailure(exception, OperatingSystem.IsWindows())
            || _IsFailedRecoveryOverTransientError(exception);
    }

    /// <summary>
    /// Whether <paramref name="exception" /> is SqlClient giving up on recovering an idle connection that broke, over a
    /// last connection attempt that failed with a fault a replay may cure. SqlClient raises it as error number 0 at
    /// severity 11, which reads as a failure of the statement, and keeps the attempt's own <c>SqlException</c> beneath
    /// it. That attempt carries an <see cref="IOException" /> only when the connection was reset, not when it was
    /// closed. The statement was never sent, so the attempt's fault is the whole story.
    /// </summary>
    private static bool _IsFailedRecoveryOverTransientError(DbException exception)
    {
        return GetErrorNumber(exception) == _ClientConnectionErrorNumber
            && exception.InnerException is DbException attempt
            && IsSqlClientException(attempt)
            && HasTransientError(attempt);
    }

    /// <summary>
    /// Whether any error <paramref name="exception" /> carries is a SqlClient timeout (<c>-2</c>) or has a
    /// connection-closing severity (20 or above). Inspects every entry in <c>Errors</c> because a mild first error
    /// can precede the timeout or connection-closing error that left the commit's outcome unknown. Fails closed when
    /// error metadata cannot be read (for example in a partially trimmed build without
    /// <c>Headless.Sql.SqlServer</c> loaded).
    /// </summary>
    public static bool HasInDoubtCommitError(DbException exception)
    {
        if (_TryInspectSqlClient(exception, out var inspected))
        {
            return inspected.HasInDoubtCommitError;
        }

        var primaryNumber = _ReadNumber(exception);
        var primarySeverity = _ReadClass(exception);

        if (primaryNumber == ClientTimeoutErrorNumber || primarySeverity >= ConnectionClosingSeverity)
        {
            return true;
        }

        // Fail closed: if either error number or severity could not be read (for example in a partially trimmed
        // build without Headless.Sql.SqlServer loaded), classify as in-doubt rather than risking a duplicate retry.
        if (primaryNumber is null || primarySeverity is null)
        {
            return true;
        }

        if (
            _ErrorsProperties.GetOrAdd(exception.GetType(), _GetErrorsProperty)?.GetValue(exception)
            is IEnumerable errors
        )
        {
            foreach (var error in errors)
            {
                if (error is null)
                {
                    continue;
                }

                var errorNumber = _ReadNumber(error);
                var errorSeverity = _ReadClass(error);

                if (
                    errorNumber == ClientTimeoutErrorNumber
                    || errorSeverity >= ConnectionClosingSeverity
                    || errorNumber is null
                    || errorSeverity is null
                )
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// The driver's error number, read via the registered typed SqlClient inspector when available or from a public
    /// <c>Number</c> property; <see langword="null" /> when the exception exposes none. On SqlClient this is the FIRST
    /// error only; classify with <see cref="RelationalFaults.GetSqlServerErrorNumbers" /> when any error in the batch
    /// counts.
    /// </summary>
    public static int? GetErrorNumber(DbException exception)
    {
        return _TryInspectSqlClient(exception, out var inspected) ? inspected.PrimaryNumber : _ReadNumber(exception);
    }

    /// <summary>
    /// The driver's severity (<c>Class</c>), read via the registered typed SqlClient inspector when available or from a
    /// public <c>Class</c> property; <see langword="null" /> when unavailable.
    /// </summary>
    public static byte? GetSeverity(DbException exception)
    {
        return _TryInspectSqlClient(exception, out var inspected) ? inspected.PrimarySeverity : _ReadClass(exception);
    }

    private static bool _TryInspectSqlClient(DbException exception, out SqlClientFaultDetails details)
    {
        if (Volatile.Read(ref _sqlClientInspector) is { } inspector && inspector(exception, out details))
        {
            return true;
        }

        details = default;
        return false;
    }

    private static int? _ReadNumber(object source)
    {
        return _NumberProperties.GetOrAdd(source.GetType(), _GetNumberProperty)?.GetValue(source) as int?;
    }

    private static byte? _ReadClass(object source)
    {
        return _ClassProperties.GetOrAdd(source.GetType(), _GetClassProperty)?.GetValue(source) as byte?;
    }

    [UnconditionalSuppressMessage(
        "Trimming",
        "IL2070:UnrecognizedReflectionPattern",
        Justification = "Headless.Sql.SqlServer registers a reflection-free SqlException inspector via ModuleInitializer for Native AOT; this fallback runs only when that provider assembly is not loaded."
    )]
    private static PropertyInfo? _GetErrorsProperty(Type type) => type.GetProperty("Errors");

    [UnconditionalSuppressMessage(
        "Trimming",
        "IL2070:UnrecognizedReflectionPattern",
        Justification = "Headless.Sql.SqlServer registers a reflection-free SqlException inspector via ModuleInitializer for Native AOT; this fallback runs only when that provider assembly is not loaded and InDoubtCommitFaults fails closed if null."
    )]
    private static PropertyInfo? _GetNumberProperty(Type type) => type.GetProperty("Number");

    [UnconditionalSuppressMessage(
        "Trimming",
        "IL2070:UnrecognizedReflectionPattern",
        Justification = "Headless.Sql.SqlServer registers a reflection-free SqlException inspector via ModuleInitializer for Native AOT; this fallback runs only when that provider assembly is not loaded and InDoubtCommitFaults fails closed if null."
    )]
    private static PropertyInfo? _GetClassProperty(Type type) => type.GetProperty("Class");
}
