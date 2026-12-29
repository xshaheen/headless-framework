// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Reflection;
using Microsoft.Data.SqlClient;

namespace Tests;

/// <summary>
/// Builds a genuine <see cref="SqlException" /> with <c>Number == 1205</c>. Microsoft.Data.SqlClient exposes no
/// public constructor, so the error, its collection, and the exception are assembled through the same internal
/// members the driver itself uses.
/// </summary>
internal static class SqlDeadlockVictim
{
    private const BindingFlags _NonPublicInstance = BindingFlags.Instance | BindingFlags.NonPublic;

    public static SqlException CreateException()
    {
        var errorConstructor = typeof(SqlError)
            .GetConstructors(_NonPublicInstance)
            .FirstOrDefault(candidate =>
            {
                var parameters = candidate.GetParameters();

                return parameters.Length == 9
                    && parameters[7].ParameterType == typeof(int)
                    && parameters[8].ParameterType == typeof(Exception);
            })
            ?? throw new InvalidOperationException("Microsoft.Data.SqlClient no longer exposes the SqlError shape.");

        var error = errorConstructor.Invoke([
            1205,
            (byte)51,
            (byte)13,
            "headless-tests",
            "Transaction (Process ID 51) was deadlocked on lock resources with another process and has been "
                + "chosen as the deadlock victim. Rerun the transaction.",
            string.Empty,
            1,
            0,
            null,
        ]);

        var errors = (SqlErrorCollection?)
            Activator.CreateInstance(
                typeof(SqlErrorCollection),
                _NonPublicInstance,
                binder: null,
                args: null,
                culture: null
            )
            ?? throw new InvalidOperationException("Microsoft.Data.SqlClient no longer exposes SqlErrorCollection.");
        var add = typeof(SqlErrorCollection).GetMethod("Add", _NonPublicInstance)
            ?? throw new InvalidOperationException(
                "Microsoft.Data.SqlClient no longer exposes SqlErrorCollection.Add."
            );
        add.Invoke(errors, [error]);

        var create = typeof(SqlException).GetMethod(
            "CreateException",
            BindingFlags.Static | BindingFlags.NonPublic,
            binder: null,
            [typeof(SqlErrorCollection), typeof(string)],
            modifiers: null
        ) ?? throw new InvalidOperationException("Microsoft.Data.SqlClient no longer exposes SqlException factory.");

        return (SqlException)create.Invoke(null, [errors, "17.00.0000"])!;
    }
}
