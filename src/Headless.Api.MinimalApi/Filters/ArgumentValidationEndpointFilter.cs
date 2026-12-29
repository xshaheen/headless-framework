// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.IO.Pipelines;
using System.Reflection;
using System.Security.Claims;
using FluentValidation;
using FluentValidation.Results;
using Headless.Mediator;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.Extensions.DependencyInjection;

namespace Headless.Api;

/// <summary>
/// Validates every handler argument whose parameter type has a registered <see cref="IValidator{T}"/>, as one
/// 422 response listing the failures of all of them.
/// </summary>
/// <remarks>
/// The arguments to validate are chosen once, when the endpoint is built, from the handler's parameters and the
/// registered services, so an endpoint with none gets no filter and pays nothing per request. A mediator request is not
/// one of them, because sending it validates it.
/// </remarks>
internal sealed class ArgumentValidationEndpointFilter : IEndpointFilter
{
    private readonly ValidatedArgument[] _arguments;

    private ArgumentValidationEndpointFilter(ValidatedArgument[] arguments)
    {
        _arguments = arguments;
    }

    public static void Apply(EndpointBuilder endpoint)
    {
        if (endpoint.Metadata.OfType<MethodInfo>().FirstOrDefault() is not { } method)
        {
            return;
        }

        if (endpoint.ApplicationServices.GetService<IServiceProviderIsService>() is not { } isService)
        {
            return;
        }

        var parameters = method.GetParameters();
        List<ValidatedArgument>? arguments = null;

        for (var i = 0; i < parameters.Length; i++)
        {
            var parameter = parameters[i];
            var parameterType = Nullable.GetUnderlyingType(parameter.ParameterType) ?? parameter.ParameterType;

            // The mediator validates its own requests when they are sent, so here they would be validated twice.
            if (
                parameterType.IsAssignableTo(typeof(IBaseRequest)) || _IsServiceOrSpecialParameter(parameter, isService)
            )
            {
                continue;
            }

            if (ArgumentValidation.For(parameterType, isService) is { } validate)
            {
                (arguments ??= []).Add(new ValidatedArgument(i, validate));
            }
        }

        if (arguments is null)
        {
            return;
        }

        var filter = new ArgumentValidationEndpointFilter([.. arguments]);
        endpoint.FilterFactories.Add((_, next) => context => filter.InvokeAsync(context, next));
    }

    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        if (EndpointValidation.BindingFailed(context.HttpContext))
        {
            return await next(context).ConfigureAwait(false);
        }

        var services = context.HttpContext.RequestServices;
        var cancellationToken = context.HttpContext.RequestAborted;
        List<ValidationFailure>? failures = null;

        foreach (var (index, validate) in _arguments)
        {
            // An optional argument the request left out has nothing to validate; a missing required one failed to bind.
            if (context.Arguments[index] is { } argument)
            {
                failures = await validate(services, argument, failures, cancellationToken).ConfigureAwait(false);
            }
        }

        return failures is null
            ? await next(context).ConfigureAwait(false)
            : EndpointValidation.UnprocessableEntity(context.HttpContext, failures);
    }

    private static bool _IsServiceOrSpecialParameter(ParameterInfo parameter, IServiceProviderIsService isService)
    {
        var hasExplicitRequestBinding = false;

        foreach (var attribute in parameter.GetCustomAttributes(inherit: true))
        {
            if (attribute is IFromServiceMetadata or FromKeyedServicesAttribute)
            {
                return true;
            }

            if (
                attribute
                is IFromBodyMetadata
                    or IFromRouteMetadata
                    or IFromQueryMetadata
                    or IFromHeaderMetadata
                    or IFromFormMetadata
                    or AsParametersAttribute
            )
            {
                hasExplicitRequestBinding = true;
            }
        }

        if (hasExplicitRequestBinding)
        {
            return false;
        }

        var type = parameter.ParameterType;

        if (
            type == typeof(HttpContext)
            || type == typeof(HttpRequest)
            || type == typeof(HttpResponse)
            || type == typeof(ClaimsPrincipal)
            || type == typeof(CancellationToken)
            || type == typeof(Stream)
            || type == typeof(PipeReader)
        )
        {
            return true;
        }

        return isService.IsService(type);
    }

    private readonly record struct ValidatedArgument(int Index, ArgumentValidator Validate);
}
