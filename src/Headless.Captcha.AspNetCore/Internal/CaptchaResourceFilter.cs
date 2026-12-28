// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Headless.Captcha.Internal;

/// <summary>
/// Runs the CAPTCHA check for <see cref="RequireCaptchaAttribute"/> as a resource filter, which MVC runs before model
/// binding reads the body.
/// </summary>
internal sealed class CaptchaResourceFilter(RequireCaptchaAttribute requirement) : IAsyncResourceFilter
{
    public async Task OnResourceExecutionAsync(ResourceExecutingContext context, ResourceExecutionDelegate next)
    {
        IEnumerable<object> metadata = context.HttpContext.GetEndpoint()?.Metadata
            ?? (IEnumerable<object>)context.ActionDescriptor.EndpointMetadata;

        if (metadata.OfType<ISkipCaptchaMetadata>().Any())
        {
            await next().ConfigureAwait(false);
            return;
        }

        // Every requirement applies: the controller's and the action's attribute, a MapControllers() convention,
        // and any filter registered through MvcOptions.Filters (such as Add<RequireCaptchaAttribute>() or AddService).
        var requirements = metadata.OfType<RequireCaptchaAttribute>().ToList();

        if (!requirements.Contains(requirement, ReferenceEqualityComparer.Instance))
        {
            requirements.Add(requirement);
        }

        var rejection = await CaptchaRequestGuard.CheckAsync(context.HttpContext, requirements).ConfigureAwait(false);

        if (rejection is not null)
        {
            var problemDetails = CaptchaProblemDetailsWriter.Create(context.HttpContext, rejection);

            context.Result = new ObjectResult(problemDetails)
            {
                StatusCode = problemDetails.Status,
                ContentTypes = { "application/problem+json" },
            };

            return;
        }

        await next().ConfigureAwait(false);
    }
}
