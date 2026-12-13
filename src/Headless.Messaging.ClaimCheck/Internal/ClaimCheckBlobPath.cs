// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Buffers;
using System.Security.Cryptography;
using System.Text;

namespace Headless.Messaging.ClaimCheck.Internal;

/// <summary>
/// The layout of claimed bodies in the container: <c>headless-claim-check/{name segment}/{UUIDv7}</c>, where the name
/// segment is the message name when it is path-safe and the hex SHA-256 of it otherwise.
/// </summary>
internal static class ClaimCheckBlobPath
{
    /// <summary>The prefix every claimed body is written under; cleanup and lifecycle rules never reach past it.</summary>
    public const string Prefix = "headless-claim-check/";

    private static readonly SearchValues<char> _SafeNameCharacters = SearchValues.Create(
        "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789._-"
    );

    /// <summary>Returns the folder a body of <paramref name="messageName"/> is written to, ending with a slash.</summary>
    public static string FolderOf(string messageName) => Prefix + _NameSegment(messageName) + "/";

    /// <summary>Returns a new path for one body of <paramref name="messageName"/>, unique per claim.</summary>
    public static string NewPath(string messageName, DateTimeOffset now) =>
        FolderOf(messageName) + Guid.CreateVersion7(now).ToString("N");

    /// <summary>Returns whether <paramref name="path"/> has the layout of a claimed body: the prefix, a name segment, an id.</summary>
    public static bool IsClaimPath(string path)
    {
        if (!path.StartsWith(Prefix, StringComparison.Ordinal))
        {
            return false;
        }

        var rest = path.AsSpan(Prefix.Length);
        var slash = rest.IndexOf('/');

        return slash > 0
            && !rest[..slash].ContainsAnyExcept(_SafeNameCharacters)
            && Guid.TryParseExact(rest[(slash + 1)..], "N", out _);
    }

    // A name that a blob key cannot carry as-is maps to its hash, which every host derives the same way.
    private static string _NameSegment(string messageName)
    {
        return
            messageName.Length > 0
            && messageName is not "." and not ".."
            && !messageName.AsSpan().ContainsAnyExcept(_SafeNameCharacters)
            ? messageName
            : Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(messageName)));
    }
}
