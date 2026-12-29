// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Reflection;
using FluentValidation;
using Headless.Mediator;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Headless.Api;

/// <summary>
/// Endpoint filter that runs all registered <see cref="IValidator{T}"/> implementations for
/// <typeparamref name="TRequest"/> before the endpoint handler is invoked.
/// </summary>
/// <typeparam name="TRequest">The request type to validate.</typeparam>
/// <remarks>
/// <para>
/// If no validators are registered the request is passed through unchanged. The validators of a mediator request
/// (<see cref="IBaseRequest"/>) do not run here, because sending it runs them.
/// Multiple validators run one after another, each with its own validation context, so validators that share scoped
/// services never run concurrently and each failure is reported once.
/// </para>
/// <para>
/// Validation failures are returned as a 422 Unprocessable Entity problem-details response —
/// the endpoint handler is never invoked. A request that leaves out an optional <typeparamref name="TRequest"/> gets a
/// 400 Bad Request. An endpoint whose handler takes no <typeparamref name="TRequest"/> is mapped wrong, so the filter
/// throws instead of blaming the client.
/// </para>
/// <para>
/// A request that ASP.NET Core could not bind passes through, so the client gets the binding failure's own response.
/// </para>
/// <para>Register via <see cref="RouteBuilderExtensions.Validate{TArgument}"/>.</para>
/// </remarks>
public sealed class MinimalApiValidatorFilter<TRequest> : IEndpointFilter
{
    private static readonly bool _IsSentRequest = typeof(TRequest).IsAssignableTo(typeof(IBaseRequest));

    /// <summary>
    /// Validates the <typeparamref name="TRequest"/> argument and either returns a problem-details
    /// response or invokes <paramref name="next"/>.
    /// </summary>
    /// <param name="context">The endpoint filter invocation context.</param>
    /// <param name="next">The next filter or endpoint handler delegate.</param>
    /// <returns>
    /// A problem-details <see cref="Microsoft.AspNetCore.Http.IResult"/> when validation fails,
    /// otherwise the result from <paramref name="next"/>.
    /// </returns>
    /// <exception cref="InvalidOperationException">
    /// The endpoint has validators for <typeparamref name="TRequest"/> and no argument of that type.
    /// </exception>
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        if (EndpointValidation.BindingFailed(context.HttpContext))
        {
            return await next(context).ConfigureAwait(false);
        }

        var requestType = typeof(TRequest);

        // Manual scan instead of OfType().FirstOrDefault(predicate): avoids two iterator allocations
        // and a closure on every validated request. Exact-type match (not subtype) is intentional.
        TRequest? request = default;
        var found = false;

        foreach (var argument in context.Arguments)
        {
            if (argument is TRequest candidate && candidate.GetType() == requestType)
            {
                request = candidate;
                found = true;
                break;
            }
        }

        // Sending the request creates and runs its validators, so none is created for it here.
        if (_IsSentRequest && found)
        {
            return await next(context).ConfigureAwait(false);
        }

        var validators = context.HttpContext.RequestServices.GetService<IEnumerable<IValidator<TRequest>>>();

        if (validators is null)
        {
            return await next(context).ConfigureAwait(false);
        }

        // Materialize once: the DI-resolved enumerable is consumed by the emptiness check and the validation
        // loop, so enumerating it twice (Any() + ToList()) would re-run a lazy source.
        var validatorList = validators.AsArray();

        if (validatorList.Length == 0)
        {
            return await next(context).ConfigureAwait(false);
        }

        if (!found)
        {
            if (_IsLeftOut(context))
            {
                var creator = context.HttpContext.RequestServices.GetRequiredService<IProblemDetailsCreator>();

                return TypedResults.Problem(creator.BadRequest());
            }

            throw new InvalidOperationException(
                $"The endpoint '{context.HttpContext.GetEndpoint()?.DisplayName}' validates '{requestType}', but its "
                    + "handler has no argument of that type. Add the parameter to the handler, or remove the validation."
            );
        }

        var failures = await ArgumentValidation
            .CollectFailuresAsync(
                validatorList,
                request!,
                context.HttpContext.RequestServices,
                failures: null,
                context.HttpContext.RequestAborted
            )
            .ConfigureAwait(false);

        return failures is null
            ? await next(context).ConfigureAwait(false)
            : EndpointValidation.UnprocessableEntity(context.HttpContext, failures);
    }

    // A handler may declare the request nullable, and then a client that sends no body reaches the filter with null.
    private static bool _IsLeftOut(EndpointFilterInvocationContext context)
    {
        var parameters = context.HttpContext.GetEndpoint()?.Metadata.GetMetadata<MethodInfo>()?.GetParameters();

        for (var i = 0; i < context.Arguments.Count; i++)
        {
            if (
                context.Arguments[i] is null
                && (
                    parameters is null
                    || i >= parameters.Length
                    || (Nullable.GetUnderlyingType(parameters[i].ParameterType) ?? parameters[i].ParameterType)
                        == typeof(TRequest)
                )
            )
            {
                return true;
            }
        }

        return false;
    }
}
