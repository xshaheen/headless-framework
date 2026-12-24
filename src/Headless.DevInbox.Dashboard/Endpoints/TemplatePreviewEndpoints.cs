// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Dashboard;
using Headless.DevInbox.Dashboard.Internal;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;

namespace Headless.DevInbox.Dashboard;

/// <summary>
/// Read-only endpoints for previewing developer-registered Razor templates under <c>{base}/api/dev-inbox/templates</c>.
/// Every HTML response rides through <see cref="DashboardResults.HtmlPreview"/> so the template's styles apply inside
/// the sandboxed frame while scripts, forms, and remote loads remain blocked.
/// </summary>
internal sealed class TemplatePreviewEndpoints(DevInboxTemplateRegistry templates)
{
    internal const string ObjectKind = "template";

    internal const string CountKey = "templates";

    private readonly DevInboxTemplateRegistry _templates = Argument.IsNotNull(templates);

    public void Map(DashboardModuleEndpoints endpoints)
    {
        Argument.IsNotNull(endpoints);

        var routes = endpoints.Routes;

        DevInboxNoStore.Apply(routes.MapGet("/templates", _List));
        DevInboxNoStore.Apply(routes.MapGet("/templates/{id}", _Detail));
        DevInboxNoStore.Apply(routes.MapGet("/templates/{id}/preview", _PreviewAsync));
        // DashboardResults.HtmlPreview sets Cache-Control: no-store and its own sandbox CSP directly.
        routes.MapGet("/templates/{id}/html", _HtmlAsync);
    }

    private JsonHttpResult<DevInboxTemplateListView> _List(string? search)
    {
        var items = _templates.Search(search).Select(static template => template.ToRow()).ToArray();

        return TypedResults.Json(
            new DevInboxTemplateListView(_templates.IsConfigured, items),
            DevInboxJsonContext.Default.DevInboxTemplateListView
        );
    }

    private IResult _Detail(string id)
    {
        return _templates.Find(id) is { } template
            ? TypedResults.Json(template.ToDetail(), DevInboxJsonContext.Default.DevInboxTemplateDetail)
            : TypedResults.NotFound();
    }

    private async Task<IResult> _PreviewAsync(
        string id,
        string? sample,
        string? culture,
        HttpContext httpContext,
        CancellationToken cancellationToken
    )
    {
        if (
            _ResolveSelection(id, sample, culture) is var (error, template, sampleEntry, cultureEntry)
            && error is not null
        )
        {
            return error;
        }

        try
        {
            var rendered = await _templates
                .RenderAsync(template!, sampleEntry!, cultureEntry!, httpContext.RequestServices, cancellationToken)
                .ConfigureAwait(false);

            return TypedResults.Json(
                new DevInboxTemplatePreviewView
                {
                    Id = template!.Id,
                    Sample = sampleEntry!.Key,
                    SampleLabel = sampleEntry.Label,
                    Culture = cultureEntry!.Key,
                    CultureLabel = cultureEntry.Label,
                    FormatCulture = cultureEntry.Culture.Name,
                    UiCulture = cultureEntry.UiCulture.Name,
                    Direction = cultureEntry.Direction,
                    Subject = rendered.Subject,
                    HasHtml = !string.IsNullOrEmpty(rendered.Html),
                    TextBody = rendered.TextBody,
                    PlainTextSource = rendered.PlainTextSource,
                },
                DevInboxJsonContext.Default.DevInboxTemplatePreviewView
            );
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
        {
            return TypedResults.Json(
                new DevInboxTemplatePreviewView
                {
                    Id = template!.Id,
                    Sample = sampleEntry!.Key,
                    SampleLabel = sampleEntry.Label,
                    Culture = cultureEntry!.Key,
                    CultureLabel = cultureEntry.Label,
                    FormatCulture = cultureEntry.Culture.Name,
                    UiCulture = cultureEntry.UiCulture.Name,
                    Direction = cultureEntry.Direction,
                    HasHtml = false,
                    RenderError = new DevInboxTemplateRenderErrorView(
                        ex.GetType().FullName ?? ex.GetType().Name,
                        ex.Message,
                        ex.StackTrace
                    ),
                },
                DevInboxJsonContext.Default.DevInboxTemplatePreviewView
            );
        }
    }

    private async Task<IResult> _HtmlAsync(
        string id,
        string? sample,
        string? culture,
        HttpContext httpContext,
        CancellationToken cancellationToken
    )
    {
        if (
            _ResolveSelection(id, sample, culture) is var (error, template, sampleEntry, cultureEntry)
            && error is not null
        )
        {
            return error;
        }

        var rendered = await _templates
            .RenderAsync(template!, sampleEntry!, cultureEntry!, httpContext.RequestServices, cancellationToken)
            .ConfigureAwait(false);

        return string.IsNullOrEmpty(rendered.Html)
            ? TypedResults.NotFound()
            : DashboardResults.HtmlPreview(rendered.Html);
    }

    private (
        IResult? Error,
        DevInboxTemplateDefinition? Template,
        DevInboxTemplateSampleEntry? Sample,
        DevInboxTemplateCultureEntry? Culture
    ) _ResolveSelection(string id, string? sample, string? culture)
    {
        if (_templates.Find(id) is not { } template)
        {
            return (TypedResults.NotFound(), null, null, null);
        }

        if (template.FindSample(sample) is not { } sampleEntry)
        {
            return (
                DashboardValidation.Problem(
                    "sample",
                    DashboardValidation.InvalidRule,
                    $"Template '{template.Id}' has no sample named '{sample}'."
                ),
                null,
                null,
                null
            );
        }

        if (template.FindCulture(culture) is not { } cultureEntry)
        {
            return (
                DashboardValidation.Problem(
                    "culture",
                    DashboardValidation.InvalidRule,
                    $"Template '{template.Id}' has no culture preset named '{culture}'."
                ),
                null,
                null,
                null
            );
        }

        return (null, template, sampleEntry, cultureEntry);
    }
}
