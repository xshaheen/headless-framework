// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Frozen;
using System.Diagnostics.CodeAnalysis;
using Microsoft.AspNetCore.Http;

namespace Headless.Tus.Internal;

/// <summary>
/// The upload endpoints declared inside <c>AddHeadlessTus</c>, by name. <c>AddHeadlessTus</c> always registers it,
/// so its absence tells <c>MapHeadlessTus</c> that the registration is missing, and a name it does not hold was
/// never declared.
/// </summary>
internal sealed class TusEndpointRegistry(IEnumerable<TusEndpointRegistration> endpoints)
{
    private readonly FrozenDictionary<string, TusEndpointRegistration> _endpoints = endpoints.ToFrozenDictionary(
        static endpoint => endpoint.Name,
        StringComparer.Ordinal
    );

    /// <summary>Whether any declared endpoint has an <see cref="ITusUploadObserver"/>.</summary>
    public bool HasObservers { get; } = endpoints.Any(static endpoint => endpoint.Observers.Count > 0);

    public bool TryGet(string name, [NotNullWhen(true)] out TusEndpointRegistration? endpoint)
    {
        return _endpoints.TryGetValue(name, out endpoint);
    }
}

/// <summary>
/// One declared upload endpoint: what the configuration factory needs beyond the endpoint's options, which are the
/// named <see cref="TusUploadEndpointOptions"/> instance with the same name.
/// </summary>
/// <param name="name">
/// The endpoint's name, which is also its options name. The default endpoint uses the default options name.
/// </param>
internal sealed class TusEndpointRegistration(string name)
{
    public string Name { get; } = name;

    /// <summary>
    /// Names the owner of the uploads a request creates or asks for, or <see langword="null"/> when the endpoint
    /// leaves that to the signed-in user.
    /// </summary>
    public Func<HttpContext, ValueTask<string?>>? OwnerKey { get; set; }

    /// <summary>
    /// The application's <see cref="ITusUploadValidator"/> types, in the order a creating request runs them.
    /// </summary>
    public List<Type> Validators { get; } = [];

    /// <summary>
    /// The application's <see cref="ITusUploadAuthorizer"/> types, in the order each non-<c>OPTIONS</c> request runs
    /// them.
    /// </summary>
    public List<Type> Authorizers { get; } = [];

    /// <summary>
    /// The application's <see cref="ITusUploadObserver"/> types, in the order a removal calls them.
    /// </summary>
    public List<Type> Observers { get; } = [];

    /// <summary>
    /// The application's <see cref="ITusUploadFinishHandler"/> types, in the order a finishing request calls them.
    /// </summary>
    public List<Type> FinishHandlers { get; } = [];

    /// <summary>
    /// Whether this endpoint allows requests with no ambient tenant when tenant scoping is enabled.
    /// </summary>
    public bool AllowsTenantless { get; set; }

    /// <summary>The endpoint as a message names it.</summary>
    public string DisplayName => Name.Length == 0 ? "The default upload endpoint" : $"The upload endpoint \"{Name}\"";
}
