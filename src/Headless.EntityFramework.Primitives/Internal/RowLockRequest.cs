// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.EntityFramework.Internal;

/// <summary>
/// The lock a query asks for. It travels as a query tag, the only caller-supplied data EF Core carries from the LINQ
/// expression to the SQL generator, and reaches the command text as a comment.
/// </summary>
internal sealed record RowLockRequest(RowLockStrength Strength, RowLockWait Wait)
{
    public const string TagPrefix = "headless:row-lock:";

    private static readonly Dictionary<string, RowLockRequest> _Requests = Enum.GetValues<RowLockStrength>()
        .SelectMany(_ => Enum.GetValues<RowLockWait>(), (strength, wait) => new RowLockRequest(strength, wait))
        .ToDictionary(request => request.ToTag(), StringComparer.Ordinal);

    public string ToTag()
    {
        return $"{TagPrefix}{Strength}:{Wait}";
    }

    public static RowLockRequest? Find(IEnumerable<string> tags)
    {
        foreach (var tag in tags)
        {
            if (_Requests.TryGetValue(tag, out var request))
            {
                return request;
            }
        }

        return null;
    }
}
