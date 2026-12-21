// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Primitives;

namespace Headless.Tabular;

/// <summary>
/// Exception raised when a tabular format guard, parser, writer, or import pipeline refuses an operation with a
/// localized framework <see cref="ErrorDescriptor" />.
/// </summary>
[PublicAPI]
public sealed class TabularException(
    ErrorDescriptor error,
    Exception? innerException = null,
    int? rowNumber = null,
    string? columnName = null,
    string? rawValue = null
) : Exception(Argument.IsNotNull(error).Description, innerException)
{
    /// <summary>Gets the localized framework error descriptor.</summary>
    public ErrorDescriptor Error { get; } = error;

    /// <summary>Gets the stable error code (<see cref="ErrorDescriptor.Code" />).</summary>
    public string Code => Error.Code;

    /// <summary>Gets the 1-based row number where the failure occurred, when applicable.</summary>
    public int? RowNumber { get; } = rowNumber;

    /// <summary>Gets the column name where the failure occurred, when applicable.</summary>
    public string? ColumnName { get; } = columnName;

    /// <summary>Gets the raw cell or record value where the failure occurred, when applicable.</summary>
    public string? RawValue { get; } = rawValue;
}
