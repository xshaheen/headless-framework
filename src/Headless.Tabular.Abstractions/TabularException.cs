// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Primitives;

namespace Headless.Tabular;

/// <summary>
/// Exception raised when a tabular format guard, parser, writer, or import pipeline refuses an operation with a
/// localized framework <see cref="Primitives.Error" />.
/// </summary>
/// <remarks>
/// It carries the error, so an HTTP request it escapes from is answered with the status of the error's kind: a file the
/// caller has to fix answers 400.
/// </remarks>
[PublicAPI]
public sealed class TabularException(
    Error error,
    Exception? innerException = null,
    int? rowNumber = null,
    string? columnName = null,
    string? rawValue = null
) : Exception(Argument.IsNotNull(error).Message, innerException), IHasError
{
    /// <summary>Gets the localized framework error.</summary>
    public Error Error { get; } = error;

    /// <summary>Gets the stable error code (<see cref="Primitives.Error.Code" />).</summary>
    public string Code => Error.Code;

    /// <summary>Gets the 1-based row number where the failure occurred, when applicable.</summary>
    public int? RowNumber { get; } = rowNumber;

    /// <summary>Gets the column name where the failure occurred, when applicable.</summary>
    public string? ColumnName { get; } = columnName;

    /// <summary>Gets the raw cell or record value where the failure occurred, when applicable.</summary>
    public string? RawValue { get; } = rawValue;
}
