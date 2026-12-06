// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Tus.Internal;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Headless.Tus;

/// <summary>
/// One upload endpoint declared through <c>AddUploadEndpoint</c> inside <c>AddHeadlessTus</c>. Its limits are the
/// endpoint's <see cref="TusUploadEndpointOptions"/>, its members say who owns its uploads and which application
/// checks they must pass, and <c>MapHeadlessTus</c> maps it to a route.
/// </summary>
[PublicAPI]
public sealed class HeadlessTusUploadEndpointBuilder
{
    private readonly HeadlessTusSetupBuilder _setup;

    internal HeadlessTusUploadEndpointBuilder(HeadlessTusSetupBuilder setup, TusEndpointRegistration endpoint)
    {
        _setup = setup;
        Endpoint = endpoint;
    }

    internal TusEndpointRegistration Endpoint { get; }

    /// <summary>
    /// Adds an application check that every upload must pass before it starts, for example a quota.
    /// </summary>
    /// <typeparam name="TValidator">The validator type.</typeparam>
    /// <returns>The builder for chaining.</returns>
    /// <remarks>
    /// The endpoint's validators run in the order they are declared, after the endpoint's own rules, and the first
    /// failure answers the creating request with that validator's status and message. The validator is resolved
    /// from the request's services on every creating request. A type the application has not registered is
    /// registered as a scoped service.
    /// </remarks>
    public HeadlessTusUploadEndpointBuilder ValidateWith<TValidator>()
        where TValidator : class, ITusUploadValidator
    {
        Endpoint.Validators.Add(typeof(TValidator));
        _setup.RegisterCrossCuttingExtension(static services => services.TryAddScoped<TValidator>());

        return this;
    }

    /// <summary>
    /// Adds an application authorization check that runs on every non-<c>OPTIONS</c> request to this endpoint
    /// (<c>POST</c>, <c>HEAD</c>, <c>PATCH</c>, and <c>DELETE</c>).
    /// </summary>
    /// <typeparam name="TAuthorizer">The authorizer type.</typeparam>
    /// <returns>The builder for chaining.</returns>
    /// <remarks>
    /// Authorizers run in declaration order, after the endpoint's own owner, tenant, and stamp checks pass, and the
    /// first refusal ends the request with the tus protocol headers attached. The authorizer is resolved from the
    /// request's services on every request. A type the application has not registered is registered as a scoped
    /// service.
    /// </remarks>
    public HeadlessTusUploadEndpointBuilder AuthorizeWith<TAuthorizer>()
        where TAuthorizer : class, ITusUploadAuthorizer
    {
        Endpoint.Authorizers.Add(typeof(TAuthorizer));
        _setup.RegisterCrossCuttingExtension(static services => services.TryAddScoped<TAuthorizer>());

        return this;
    }

    /// <summary>
    /// Adds an application observer that is told before one of this endpoint's uploads is removed: by its client,
    /// by the endpoint when it refuses the upload's content, or by the expired-uploads cleanup.
    /// </summary>
    /// <typeparam name="TObserver">The observer type.</typeparam>
    /// <returns>The builder for chaining.</returns>
    /// <remarks>
    /// Observers run in declaration order, each resolved from a service scope created for the call, and the upload
    /// is deleted only once all of them returned. A type the application has not registered is registered as a
    /// scoped service. <see cref="ITusUploadObserver"/> states what a failing observer does and how often one is
    /// called.
    /// </remarks>
    public HeadlessTusUploadEndpointBuilder ObserveWith<TObserver>()
        where TObserver : class, ITusUploadObserver
    {
        Endpoint.Observers.Add(typeof(TObserver));
        _setup.RegisterCrossCuttingExtension(static services => services.TryAddScoped<TObserver>());

        return this;
    }

    /// <summary>
    /// Adds an application handler that acts on each of this endpoint's uploads inside the request that stored its
    /// last byte, before the client gets the answer.
    /// </summary>
    /// <typeparam name="THandler">The handler type.</typeparam>
    /// <returns>The builder for chaining.</returns>
    /// <remarks>
    /// Handlers run in declaration order, each resolved from a service scope created for the call. A type the
    /// application has not registered is registered as a scoped service. <see cref="ITusUploadFinishHandler"/> states
    /// what a failing handler does and how often one is called.
    /// </remarks>
    public HeadlessTusUploadEndpointBuilder OnFinishWith<THandler>()
        where THandler : class, ITusUploadFinishHandler
    {
        Endpoint.FinishHandlers.Add(typeof(THandler));
        _setup.RegisterCrossCuttingExtension(static services => services.TryAddScoped<THandler>());

        return this;
    }

    /// <summary>
    /// Allows requests to this endpoint to run with no ambient tenant even when
    /// <c>tenancy.Tus(t => t.ScopeByTenant())</c> is enabled.
    /// </summary>
    /// <returns>The builder for chaining.</returns>
    /// <remarks>
    /// <para>
    /// Use this for host-level or cross-tenant surfaces (such as an admin console or a signed-in user's own profile)
    /// that share a host and upload store with tenant-scoped endpoints. When a request carries an ambient tenant,
    /// its uploads are still validated and stored under that tenant; when it has no ambient tenant, its uploads are
    /// stored outside any tenant folder and stamped with no tenant.
    /// </para>
    /// <para>
    /// Uploads created with a tenant and uploads created with no tenant remain isolated from one another: each
    /// caller can reach only uploads whose tenant matches its own.
    /// </para>
    /// </remarks>
    public HeadlessTusUploadEndpointBuilder AllowTenantless()
    {
        Endpoint.AllowsTenantless = true;

        return this;
    }

    /// <summary>
    /// Names the owner of the endpoint's uploads from the request, in place of the signed-in user.
    /// </summary>
    /// <param name="ownerKey">
    /// Returns the owner key of the request, for example a workspace id read from the route, or
    /// <see langword="null"/> when the request has none.
    /// </param>
    /// <returns>The builder for chaining.</returns>
    /// <remarks>
    /// <para>
    /// The key a creating request returns is recorded on the upload. Every later request for that upload must
    /// return the same key, compared by ordinal, or it is answered as not found, exactly like a request for an
    /// upload that does not exist. A request whose key is <see langword="null"/>, empty, or white space is refused:
    /// with the host's authentication challenge when nobody is signed in, and with 403 when the caller is signed
    /// in. A creating request whose key is longer than 256 characters is refused with 400.
    /// </para>
    /// <para>
    /// The endpoint trusts the key as returned: it does not check that the caller may act for that owner. Return
    /// a value the application has already authorized for the caller, for example behind an authorization policy
    /// on the mapped endpoint. The function runs on every request to the endpoint. Without it the owner is the
    /// signed-in user's id, read from <c>ICurrentUser</c>.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="ownerKey"/> is <see langword="null"/>.</exception>
    public HeadlessTusUploadEndpointBuilder OwnedBy(Func<HttpContext, string?> ownerKey)
    {
        Argument.IsNotNull(ownerKey);

        Endpoint.OwnerKey = context => ValueTask.FromResult(ownerKey(context));

        return this;
    }

    /// <inheritdoc cref="OwnedBy(Func{HttpContext, string})"/>
    /// <param name="ownerKey">
    /// Returns the owner key of the request, for example one looked up for the signed-in user, or
    /// <see langword="null"/> when the request has none.
    /// </param>
    public HeadlessTusUploadEndpointBuilder OwnedBy(Func<HttpContext, ValueTask<string?>> ownerKey)
    {
        Argument.IsNotNull(ownerKey);

        Endpoint.OwnerKey = ownerKey;

        return this;
    }
}
