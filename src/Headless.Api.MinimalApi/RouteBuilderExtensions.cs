// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Features;
using Headless.Permissions;
using Headless.Primitives;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

namespace Headless.Api;

public static class RouteBuilderExtensions
{
    /// <summary>Requires exactly one strong <c>If-Match</c> entity tag before invoking the endpoint.</summary>
    /// <param name="builder">The route handler builder to configure.</param>
    /// <returns><paramref name="builder"/> for chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="builder"/> is <see langword="null"/>.</exception>
    public static RouteHandlerBuilder RequireIfMatch(this RouteHandlerBuilder builder)
    {
        return builder.RequireIfMatch(allowCreateOnly: false);
    }

    /// <summary>
    /// Requires exactly one strong <c>If-Match</c> entity tag before invoking the endpoint, or, when
    /// <paramref name="allowCreateOnly"/> is <see langword="true"/>, <c>If-None-Match: *</c> in its place.
    /// </summary>
    /// <param name="builder">The route handler builder to configure.</param>
    /// <param name="allowCreateOnly">
    /// <see langword="true"/> to also accept <c>If-None-Match: *</c> in place of <c>If-Match</c>, as a write that creates
    /// the resource only when none exists. The handler reads it from <see cref="IIfMatchContext.IsCreateOnly"/>. See
    /// <see cref="RequireIfMatchAttribute.AllowCreateOnly"/>.
    /// </param>
    /// <returns><paramref name="builder"/> for chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="builder"/> is <see langword="null"/>.</exception>
    public static RouteHandlerBuilder RequireIfMatch(this RouteHandlerBuilder builder, bool allowCreateOnly)
    {
        Argument.IsNotNull(builder);

        var requirement = new RequireIfMatchAttribute { AllowCreateOnly = allowCreateOnly };

        // The marker tells IfMatchMatcherPolicy this endpoint already has its check, so the precondition runs once.
        return builder
            .WithMetadata(requirement, IfMatchEnforcedMetadata.Instance)
            .AddEndpointFilter(new IfMatchEndpointFilter(requirement));
    }

    /// <summary>
    /// Requires the current user to be granted <paramref name="permission"/>. An anonymous caller is challenged (401),
    /// and a caller without the permission is refused (403). An undefined or disabled permission is never granted.
    /// </summary>
    /// <remarks>
    /// The app must call <c>AddHeadlessPermissions</c>, which registers the handler that reads the grants. The app's
    /// default authorization policy applies too, unless the endpoint names a policy of its own, which then applies in
    /// its place. The fallback policy does not apply. A call on a route group and one on an endpoint inside it both
    /// apply. An MVC action names the same permission with <c>[Authorize("Orders.Edit")]</c>, because an attribute
    /// cannot take a field.
    /// </remarks>
    /// <typeparam name="TBuilder">The endpoint or route group builder type.</typeparam>
    /// <param name="builder">The endpoint or route group builder to configure.</param>
    /// <param name="permission">The permission the caller must be granted.</param>
    /// <returns><paramref name="builder"/> for chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="builder"/> or <paramref name="permission"/> is <see langword="null"/>.</exception>
    public static TBuilder RequirePermission<TBuilder>(this TBuilder builder, Permission permission)
        where TBuilder : IEndpointConventionBuilder
    {
        Argument.IsNotNull(builder);
        Argument.IsNotNull(permission);

        // Not RequireAuthorization(permission.Name): a policy name carries the app's PolicyNamePrefix, and an undefined
        // one fails the request with a 500 instead of refusing it.
        return builder.RequireBesidePolicy(new PermissionRequirement(permission));
    }

    /// <summary>
    /// Records that the endpoint deliberately needs a signed-in caller but no permission, so the endpoint inventory of
    /// <c>Headless.Permissions.Testing</c> accepts it. It changes nothing at run time: call it beside
    /// <c>RequireAuthorization()</c>. See <see cref="ExemptFromPermissionsAttribute"/>.
    /// </summary>
    /// <typeparam name="TBuilder">The endpoint or route group builder type.</typeparam>
    /// <param name="builder">The endpoint or route group builder to configure.</param>
    /// <param name="reason">Why the endpoint needs no permission, such as "every signed-in user reads their own profile".</param>
    /// <returns><paramref name="builder"/> for chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="builder"/> or <paramref name="reason"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="reason"/> is empty or white space.</exception>
    public static TBuilder ExemptFromPermissions<TBuilder>(this TBuilder builder, string reason)
        where TBuilder : IEndpointConventionBuilder
    {
        Argument.IsNotNull(builder);

        return builder.WithMetadata(new ExemptFromPermissionsAttribute(reason));
    }

    /// <summary>Makes the endpoint available only while at least one of <paramref name="features"/> is enabled.</summary>
    /// <inheritdoc cref="RequireFeatures{TBuilder}(TBuilder, bool, Feature{bool}[])"/>
    public static TBuilder RequireFeatures<TBuilder>(this TBuilder builder, params Feature<bool>[] features)
        where TBuilder : IEndpointConventionBuilder => builder.RequireFeatures(requiresAll: false, features);

    /// <summary>
    /// Makes the endpoint available only while <paramref name="features"/> are enabled: all of them when
    /// <paramref name="requiresAll"/> is <see langword="true"/>, otherwise any one.
    /// </summary>
    /// <remarks>
    /// The app must call <c>AddHeadlessFeatures</c>, which registers the handler that reads the features. The check adds
    /// no sign-in requirement: with the feature off, an anonymous caller is challenged (401) and a signed-in one is
    /// refused (403). The app's default and fallback policies stay in force, unlike with
    /// <c>RequireAuthorization(policy =&gt; policy.RequireFeatures(...))</c>. A call on a route group and one on an endpoint
    /// inside it both apply.
    /// </remarks>
    /// <typeparam name="TBuilder">The endpoint or route group builder type.</typeparam>
    /// <param name="builder">The endpoint or route group builder to configure.</param>
    /// <param name="requiresAll">
    /// <see langword="true"/> to require every feature; <see langword="false"/> to require at least one.
    /// </param>
    /// <param name="features">The features, at least one.</param>
    /// <returns><paramref name="builder"/> for chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="builder"/>, <paramref name="features"/>, or one of its items is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="features"/> is empty.</exception>
    public static TBuilder RequireFeatures<TBuilder>(
        this TBuilder builder,
        bool requiresAll,
        params Feature<bool>[] features
    )
        where TBuilder : IEndpointConventionBuilder
    {
        Argument.IsNotNull(builder);
        Argument.IsNotNullOrEmpty(features);
        Argument.HasNoNulls(features);

        return builder.WithMetadata(
            new RequiresFeatureAttribute([.. features.Select(static x => x.Name)]) { IsAnd = requiresAll }
        );
    }

    /// <summary>
    /// Keeps the endpoint reachable while a feature is off, over every feature requirement it declares or inherits from a
    /// route group. Its other policies still apply. See <see cref="DisableFeatureCheckAttribute"/>.
    /// </summary>
    /// <typeparam name="TBuilder">The endpoint or route group builder type.</typeparam>
    /// <param name="builder">The endpoint or route group builder to configure.</param>
    /// <returns><paramref name="builder"/> for chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="builder"/> is <see langword="null"/>.</exception>
    public static TBuilder DisableFeatureCheck<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder
    {
        Argument.IsNotNull(builder);

        return builder.WithMetadata(new DisableFeatureCheckAttribute());
    }

    /// <summary>
    /// Declares the error codes the endpoint can answer, for the API document and the clients generated from it. Each
    /// answers with the status of the kind its error catalog states. See <see cref="ProducesErrorCodeAttribute"/>.
    /// </summary>
    /// <remarks>
    /// The status is read from the catalog when the API document is built, which fails for a code no catalog has. Declare
    /// such a code with <see cref="ProducesErrorCode{TBuilder}"/>.
    /// </remarks>
    /// <typeparam name="TBuilder">The endpoint or route group builder type.</typeparam>
    /// <param name="builder">The endpoint or route group builder to configure.</param>
    /// <param name="codes">The error codes, such as <c>OrderErrors.Codes.AlreadyCancelled</c>.</param>
    /// <returns><paramref name="builder"/> for chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="builder"/> or <paramref name="codes"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">There is no code, or one is <see langword="null"/>, empty, or white space.</exception>
    public static TBuilder ProducesErrorCodes<TBuilder>(this TBuilder builder, params string[] codes)
        where TBuilder : IEndpointConventionBuilder
    {
        Argument.IsNotNull(builder);
        Argument.IsNotNullOrEmpty(codes);

        return builder.WithMetadata([.. codes.Select(static code => new ProducesErrorCodeAttribute(code))]);
    }

    /// <summary>
    /// Declares an HTTP problem status and error code the endpoint can answer, for the API document and the clients
    /// generated from it. Use it for a code no error catalog has, or one that answers with another status than the kind
    /// of its catalog: <see cref="ProducesErrorCodes{TBuilder}"/> needs no status. See
    /// <see cref="ProducesErrorCodeAttribute"/>.
    /// </summary>
    /// <typeparam name="TBuilder">The endpoint or route group builder type.</typeparam>
    /// <param name="builder">The endpoint or route group builder to configure.</param>
    /// <param name="statusCode">The HTTP error status code (400 to 599) of the response that carries <paramref name="code"/>.</param>
    /// <param name="code">The machine-readable error code, such as <c>OrderErrors.Codes.AlreadyCancelled</c>.</param>
    /// <returns><paramref name="builder"/> for chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="builder"/> or <paramref name="code"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="statusCode"/> is not between 400 and 599.</exception>
    /// <exception cref="ArgumentException"><paramref name="code"/> is empty or white space.</exception>
    public static TBuilder ProducesErrorCode<TBuilder>(this TBuilder builder, int statusCode, string code)
        where TBuilder : IEndpointConventionBuilder
    {
        Argument.IsNotNull(builder);

        return builder.WithMetadata(new ProducesErrorCodeAttribute(statusCode, code));
    }

    /// <summary>
    /// Emits an <c>ETag</c> response field when a successful endpoint result exposes
    /// <see cref="IHasEntityTag"/>.
    /// </summary>
    /// <typeparam name="TBuilder">The endpoint convention builder type, such as a route group or a route handler.</typeparam>
    /// <param name="builder">The builder to configure.</param>
    /// <returns><paramref name="builder"/> for chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="builder"/> is <see langword="null"/>.</exception>
    public static TBuilder WithEntityTag<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder
    {
        Argument.IsNotNull(builder);

        return builder.AddEndpointFilter(new EntityTagResponseEndpointFilter());
    }

    /// <summary>
    /// Lets the handler finish after the client disconnects, on every endpoint the builder configures. Use it for a
    /// write that must not stop halfway.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The handler's <see cref="CancellationToken"/> and <see cref="HttpContext.RequestAborted"/> are never cancelled
    /// once the handler's arguments are bound. Reading the request body still stops when the client disconnects, and
    /// the handler does not run then. A request timeout does not cancel the handler either, so give a call that can
    /// hang its own timeout.
    /// </para>
    /// <para>
    /// Take the token as a parameter of the handler. One held inside an <c>[AsParameters]</c> type is copied before it
    /// can be replaced, so building such an endpoint throws an <see cref="InvalidOperationException"/> naming the member.
    /// </para>
    /// <para>
    /// On <c>MapControllers()</c> it covers every MVC action. For one action, pass
    /// <see cref="CancellationToken.None"/> to the calls that must finish.
    /// </para>
    /// </remarks>
    /// <typeparam name="TBuilder">The endpoint convention builder type, such as a route group or a route handler.</typeparam>
    /// <param name="builder">The builder to configure.</param>
    /// <returns><paramref name="builder"/> for chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="builder"/> is <see langword="null"/>.</exception>
    public static TBuilder RunToCompletion<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder
    {
        Argument.IsNotNull(builder);

        // The filter must be in place before the request delegate is built, so it is a regular convention.
        builder.Add(static endpoint => RunToCompletionEndpointFilter.Apply(endpoint));

        return builder;
    }

    /// <summary>
    /// Adds <see cref="MinimalApiValidatorFilter{TRequest}"/> to the endpoint, which runs all registered
    /// <see cref="global::FluentValidation.IValidator{T}"/> implementations for <typeparamref name="TArgument"/>
    /// before the endpoint handler is invoked.
    /// </summary>
    /// <remarks>
    /// A mediator request passes through, because sending it validates it. Headless.OpenApi documents the 400 the filter
    /// writes for a missing body and the 422 it writes for validation errors on every operation, so the filter adds no
    /// response metadata.
    /// </remarks>
    /// <typeparam name="TArgument">The request type whose validators should be applied.</typeparam>
    /// <param name="builder">The route handler builder to add the filter to.</param>
    /// <returns><paramref name="builder"/> for chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="builder"/> is <see langword="null"/>.</exception>
    public static RouteHandlerBuilder Validate<TArgument>(this RouteHandlerBuilder builder)
    {
        Argument.IsNotNull(builder);

        return builder.AddEndpointFilter<MinimalApiValidatorFilter<TArgument>>();
    }

    /// <summary>
    /// Validates, on every endpoint the builder configures, each handler argument whose parameter type has a
    /// registered <see cref="global::FluentValidation.IValidator{T}"/>. Apply it to a route group to validate every
    /// endpoint in the group.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The arguments are chosen once per endpoint when the endpoint is built: an endpoint with no validated
    /// parameter gets no filter. All failures of all validated arguments return together as one 422 response; the
    /// handler does not run. Headless.OpenApi documents that 422 on every operation, so the filter adds no response
    /// metadata.
    /// </para>
    /// <para>
    /// A mediator request is left out, because sending it validates it. An endpoint that takes one and never sends it
    /// is therefore not validated.
    /// </para>
    /// <para>
    /// Do not also apply <see cref="Validate{TArgument}"/> for the same argument, or its validators run twice.
    /// </para>
    /// </remarks>
    /// <typeparam name="TBuilder">The endpoint convention builder type, such as a route group or a route handler.</typeparam>
    /// <param name="builder">The builder to configure.</param>
    /// <returns><paramref name="builder"/> for chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="builder"/> is <see langword="null"/>.</exception>
    public static TBuilder ValidateArguments<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder
    {
        Argument.IsNotNull(builder);

        // The filter must be in place before the request delegate is built, so it is a regular convention.
        builder.Add(static endpoint => ArgumentValidationEndpointFilter.Apply(endpoint));

        return builder;
    }

    /// <summary>
    /// Refuses an enum sent as a number in a route, query, header, or form value on every endpoint the builder
    /// configures, answering 400 <c>g:invalid_parameter_value</c> naming it, as the JSON body refuses it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// ASP.NET Core parses an enum outside the body with <c>Enum.TryParse</c>, which binds the member name exactly as
    /// declared and refuses anything else, but also binds a number. The Headless web preset writes enums under their
    /// member names, so everything except the number is left to ASP.NET Core: other casing, an unknown name, and a
    /// <c>[JsonStringEnumMemberName]</c> alias answer its own generic 400, as does any other value it cannot parse. The
    /// check reads the values in place and allocates nothing.
    /// </para>
    /// <para>
    /// <see cref="HeadlessApiSurfaceEndpointRouteBuilderExtensions.MapApiSurface"/> applies it to every endpoint of a
    /// surface; call it on any other group or endpoint. The values to check are chosen once per endpoint when the
    /// endpoint is built, an endpoint with no enum parameter runs unchanged, and applying it twice has no further
    /// effect.
    /// </para>
    /// </remarks>
    /// <typeparam name="TBuilder">The endpoint convention builder type, such as a route group or a route handler.</typeparam>
    /// <param name="builder">The builder to configure.</param>
    /// <returns><paramref name="builder"/> for chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="builder"/> is <see langword="null"/>.</exception>
    public static TBuilder RejectEnumNumbers<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder
    {
        Argument.IsNotNull(builder);

        // It wraps the request delegate, which exists only once the endpoint is built, so it is a final convention.
        builder.Finally(static endpoint => EnumNumberGuard.Apply(endpoint));

        return builder;
    }

    /// <summary>
    /// Treats a form field sent blank as not sent, on every endpoint the builder configures that binds a form, so an
    /// optional member binds <see langword="null"/> and a required one answers 400.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A browser sends every input of a form, the untouched ones as empty text, which ASP.NET Core binds as an empty
    /// string or refuses for a type it cannot parse. A field is blank when every value sent under its name is empty or
    /// white space. Do not use it where a client clears a value by sending it empty, because the handler cannot tell a
    /// cleared field from an absent one.
    /// </para>
    /// <para>
    /// An item of a collection whose fields are all blank stays as it was sent: ASP.NET Core reads a collection up to
    /// its first missing index, so removing <c>Phones[0]</c> would lose <c>Phones[1]</c>. A form with no field left for a
    /// form parameter the handler declares non-nullable answers 400 without running the handler.
    /// </para>
    /// <para>
    /// ASP.NET Core requires every constructor parameter of a form type, even a nullable one or one with a default, so a
    /// blank one answers 400. Declare the optional fields of a positional record as properties:
    /// <c>record Profile(string Name) { public string? Nickname { get; init; } }</c>.
    /// </para>
    /// <para>
    /// An object whose fields are all blank usually binds <see langword="null"/>. ASP.NET Core can still create one that
    /// holds a collection, directly or in a nested object, for example from a blank item (<c>Filter.Tags[0]</c>) or for
    /// an <see cref="IFormFileCollection"/>, which it binds without any file. Such an object answers 400 when a member it
    /// requires is blank, and a nullable property marked <see langword="required"/> is one. So in an optional object that
    /// holds a collection, declare every other member as a nullable property and mark none of them as required.
    /// </para>
    /// </remarks>
    /// <typeparam name="TBuilder">The endpoint convention builder type, such as a route group or a route handler.</typeparam>
    /// <param name="builder">The builder to configure.</param>
    /// <returns><paramref name="builder"/> for chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="builder"/> is <see langword="null"/>.</exception>
    public static TBuilder TreatBlankFormValuesAsMissing<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder
    {
        Argument.IsNotNull(builder);

        // A filter must be in place before the request delegate is built, and the fields are removed around that
        // delegate, which exists only afterwards.
        builder.Add(static endpoint => BlankFormValues.RefuseMissingForm(endpoint));
        builder.Finally(static endpoint => BlankFormValues.Apply(endpoint));

        return builder;
    }

    /// <summary>
    /// Maps every endpoint group of the modules added with <c>services.AddModule&lt;TModule&gt;()</c>. Call it once, on the
    /// application or on one route group, to put every group under that route group's prefix and conventions.
    /// </summary>
    /// <remarks>
    /// Modules map in the order they were added, and the groups of one module in the ordinal order of their names. A host
    /// that adds a module and never calls this method fails at startup. To give some groups another prefix or policy, set
    /// the policy on the endpoints inside the group's own <c>Map</c>.
    /// </remarks>
    /// <param name="endpoints">
    /// The application or route group to map on. A route group's prefix and conventions apply to every endpoint this call maps.
    /// </param>
    /// <returns><paramref name="endpoints"/> for chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="endpoints"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException">No added module has an endpoint group, or this method was already called.</exception>
    public static IEndpointRouteBuilder MapEndpoints(this IEndpointRouteBuilder endpoints)
    {
        Argument.IsNotNull(endpoints);

        EndpointGroupMappings.Of(endpoints).MapRecorded(endpoints);

        return endpoints;
    }

    /// <summary>
    /// Maps a GET route that returns the localized display values for enum <typeparamref name="TEnum"/> wrapped in a
    /// <see cref="CollectionEnvelope{T}"/> (<c>{ "items": [...] }</c>), varying responses by <c>Accept-Language</c>.
    /// </summary>
    /// <typeparam name="TEnum">The enum type to retrieve locale values for.</typeparam>
    /// <param name="endpoints">The route builder.</param>
    /// <param name="pattern">The route pattern.</param>
    /// <returns>The endpoint builder for further conventions.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="endpoints"/> or <paramref name="pattern"/> is <see langword="null"/>.</exception>
    public static RouteHandlerBuilder MapGetLocaleValues<TEnum>(
        this IEndpointRouteBuilder endpoints,
        [StringSyntax("Route")] string pattern
    )
        where TEnum : struct, Enum
    {
        Argument.IsNotNull(endpoints);
        Argument.IsNotNull(pattern);

        return endpoints.MapGet(pattern, _GetLocaleValues<TEnum>).VaryByAcceptLanguage();
    }

    // Static method group instead of a lambda: avoids allocating a closure per mapping while preserving OpenAPI metadata.
    private static Ok<CollectionEnvelope<EnumLocale<TEnum>>> _GetLocaleValues<TEnum>(
        [FromServices] IEnumLocaleAccessor localeAccessor
    )
        where TEnum : struct, Enum
    {
        return TypedResults.Ok(CollectionEnvelope.FromArray(localeAccessor.GetLocale<TEnum>()));
    }
}
