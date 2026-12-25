// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Context;

namespace Headless.Permissions;

/// <summary>
/// Grant provider that resolves permissions directly against the authenticated user's id.
/// Queries <see cref="IPermissionGrantStore"/> with <c>providerName = "User"</c> and
/// <c>providerKey = userId</c>. Returns <c>Undefined</c> for anonymous principals (null user id).
/// </summary>
[PublicAPI]
public sealed class UserPermissionGrantProvider(IPermissionGrantStore grantStore)
    : StorePermissionGrantProvider(grantStore)
{
    /// <summary>The fixed provider name (<c>"User"</c>) used as the <c>providerName</c> key in the grant store.</summary>
    public const string ProviderName = PermissionGrantProviderNames.User;

    /// <inheritdoc/>
    public override string Name => ProviderName;

    public override async Task<MultiplePermissionGrantStatusResult> CheckAsync(
        IReadOnlyCollection<PermissionDefinition> permissions,
        ICurrentUser currentUser,
        CancellationToken cancellationToken = default
    )
    {
        var permissionNames = permissions.Select(static x => x.Name).Distinct(StringComparer.Ordinal).ToList();
        var userId = currentUser.UserId?.ToString();

        if (userId is null)
        {
            return new MultiplePermissionGrantStatusResult(permissionNames, [], PermissionGrantStatus.Undefined);
        }

        var statusMap = await Store
            .IsGrantedAsync(permissionNames, Name, userId, cancellationToken)
            .ConfigureAwait(false);

        return ToResult(permissionNames, userId, permissionNames.ConvertAll(name => statusMap.GetValueOrDefault(name)));
    }

    /// <summary>Reports the status the user holds for each name; <paramref name="statuses"/> is indexed like the names.</summary>
    internal static MultiplePermissionGrantStatusResult ToResult(
        List<string> permissionNames,
        string userId,
        List<PermissionGrantStatus> statuses
    )
    {
        var result = new MultiplePermissionGrantStatusResult();

        // Identical for every iteration; hoisted so one array serves all results.
        string[] providerKeys = [userId];

        for (var i = 0; i < permissionNames.Count; i++)
        {
            result.Add(
                permissionNames[i],
                statuses[i] switch
                {
                    PermissionGrantStatus.Granted => PermissionGrantResult.Granted(providerKeys),
                    PermissionGrantStatus.Prohibited => PermissionGrantResult.Prohibited(providerKeys),
                    _ => PermissionGrantResult.Undefined(providerKeys),
                }
            );
        }

        return result;
    }
}
