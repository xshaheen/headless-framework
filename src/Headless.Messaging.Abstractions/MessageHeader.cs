// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.ObjectModel;

namespace Headless.Messaging;

/// <summary>
/// A read-only view of the message headers.
/// </summary>
/// <remarks>
/// The dictionary is copied at construction time using ordinal key comparison, so mutation of the
/// original source dictionary after construction has no effect. Direct key mutation is unsupported.
/// Response and callback mutations are managed on <see cref="ConsumeContext"/>.
/// </remarks>
[PublicAPI]
public sealed class MessageHeader : ReadOnlyDictionary<string, string?>
{
    /// <summary>Initializes a new snapshot from the supplied header dictionary.</summary>
    /// <param name="dictionary">The source headers to copy.</param>
    public MessageHeader(IDictionary<string, string?> dictionary)
        : base(new Dictionary<string, string?>(dictionary, StringComparer.Ordinal)) { }

    private MessageHeader(Dictionary<string, string?> ordinalHeaders)
        : base(ordinalHeaders) { }

    /// <summary>
    /// A read-only view over <paramref name="headers"/> that shares them instead of copying, for a caller that never
    /// changes them while the view is in use. Headers that do not compare their keys ordinally are copied, because a view
    /// would keep their comparison.
    /// </summary>
    internal static MessageHeader View(IDictionary<string, string?> headers)
    {
#pragma warning disable MA0024 // Asks which comparer a dictionary uses; the default one compares strings ordinally.
        return
            headers is Dictionary<string, string?> dictionary
            && (
                ReferenceEquals(dictionary.Comparer, StringComparer.Ordinal)
                || ReferenceEquals(dictionary.Comparer, EqualityComparer<string>.Default)
            )
            ? new MessageHeader(ordinalHeaders: dictionary)
            : new MessageHeader(dictionary: headers);
#pragma warning restore MA0024
    }

    internal MessageHeader()
        : base(new Dictionary<string, string?>(StringComparer.Ordinal)) { }
}
