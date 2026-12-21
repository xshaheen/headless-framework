// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Security.Cryptography;
using System.Text;
using Headless.Checks;

namespace Headless.Hosting.Schema;

/// <summary>
/// The checksum contract between the schema runner's history rows and any deploy-time tooling that writes them:
/// SHA-256 over the step's SQL with line endings normalized to Unix, so a file checked out with CRLF keeps its
/// checksum. A description change alone does not invalidate it.
/// </summary>
[PublicAPI]
public static class SchemaRunnerChecksum
{
    /// <summary>Returns the checksum the history table records for <paramref name="step"/>.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="step"/> is <see langword="null"/>.</exception>
    public static string ForStep(SchemaStep step)
    {
        Argument.IsNotNull(step);

        return ForSql(step.Sql);
    }

    /// <summary>
    /// Returns the checksum the history table records for a step whose SQL is <paramref name="sql"/>: the value a
    /// restored step lists in <see cref="SchemaStep.SupersededChecksums"/> for a text that shipped by mistake.
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="sql"/> is <see langword="null"/>.</exception>
    public static string ForSql(string sql)
    {
        Argument.IsNotNull(sql);

        var normalized = sql.Replace("\r\n", "\n", StringComparison.Ordinal);

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)));
    }
}
