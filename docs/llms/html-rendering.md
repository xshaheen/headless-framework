---
domain: HTML Rendering
packages: HtmlRendering.Abstractions, HtmlRendering, HtmlRendering.Razor, HtmlRendering.Testing
---

# HTML Rendering

> Typed, HTML-encoded, culture-aware HTML rendering for printable documents and branded email layouts using Razor components with no web host required.

## Orientation

Install `Headless.HtmlRendering.Abstractions` in projects that call `IHtmlRenderer` or author custom templates on `HtmlTemplateBase<TModel>` / `HtmlComponentBase`. Also reference `Headless.HtmlRendering.Razor` in template libraries that use the built-in print or email layouts (`PrintDocumentLayout`, `EmailDocumentLayout`, `HtmlDocumentLayout`, `Ltr`, `EmailButton`, `EmailDivider`). Install `Headless.HtmlRendering` and `Headless.HtmlRendering.Razor` at the composition root. Install `Headless.HtmlRendering.Testing` in unit and snapshot test projects.

| Need | Package | Entry point |
| --- | --- | --- |
| Template contracts and `IHtmlRenderer` | `Headless.HtmlRendering.Abstractions` | `IHtmlRenderer`, `IHtmlTemplate<TModel>`, `HtmlTemplateBase<TModel>`, `HtmlComponentBase`, `HtmlRenderOptions`, `HtmlRenderContext` |
| DI registration and provider gates | `Headless.HtmlRendering` | `AddHeadlessHtmlRendering(Action<HeadlessHtmlRenderingSetupBuilder>)` |
| Razor renderer, RTL print & email layouts | `Headless.HtmlRendering.Razor` | `UseRazor(...)`, `HtmlDocumentLayout`, `PrintDocumentLayout`, `EmailDocumentLayout`, `Ltr`, `EmailButton`, `EmailDivider` |
| Standalone unit and snapshot tests | `Headless.HtmlRendering.Testing` | `HtmlTestRenderer`, `HtmlSnapshotNormalizer` |

Use `Headless.NET.Sdk.Razor` for projects that contain `.razor` templates. Short localized text (email subjects, SMS, push notifications) stays in `Headless.Generator.Resources` catalogs ([Utilities](utilities.md#headlessgeneratorresources)).

```csharp
builder.Services.AddHeadlessHtmlRendering(setup => setup.UseRazor());
```

**Verify:** start the host. A missing provider, multiple providers, or a second `AddHeadlessHtmlRendering` call throws `InvalidOperationException` during registration. An invalid `DefaultCulture` fails startup with `OptionsValidationException`. Render one template in a test with `HtmlTestRenderer` and assert `<html lang="..." dir="...">` and HTML-encoded dynamic text.

## Agent Rules

- Call `AddHeadlessHtmlRendering` once per service collection and select exactly one provider (`UseRazor()`). Zero providers, multiple providers, or a second call throws `InvalidOperationException` without mutating the service collection.
- Inherit typed templates from `HtmlTemplateBase<TModel>` and render them with `renderer.RenderAsync<TTemplate, TModel>(model, options, cancellationToken)` so model types and template properties are checked at compile time. Use the dictionary overload only when a component declares multiple independent `[Parameter]` properties.
- Pass an explicit `HtmlRenderOptions` (`HtmlRenderOptions.ForCulture("ar-EG")`, or `HtmlRenderOptions.ForCulture("en-US", uiCulture: "ar-EG")`) when rendering for a specific recipient or document language in a background worker, job, or message consumer. Never rely on the worker's ambient culture for recipient-facing output.
- Do not inject `Microsoft.AspNetCore.Components.Web.HtmlRenderer` directly or register it as a singleton. `HtmlRenderer` retains every rendered component until disposed and serializes calls through a single dispatcher; `IHtmlRenderer` opens and disposes an `AsyncServiceScope` and `HtmlRenderer` per render.
- Do not override `RazorHtmlRenderingOptions.HtmlEncoder` with `HtmlEncoder.Default` when rendering Arabic or other non-ASCII scripts unless you specifically want numeric `&#x...;` entities. The default encoder uses `UnicodeRanges.All`, which outputs clean UTF-8 while still HTML-encoding `<`, `>`, `&`, `"`, and `'`.
- Wrap LTR tokens inside Arabic RTL prose (invoice numbers, phone numbers, negative amounts, dates, URLs) in `<Ltr>` for print documents or `<Ltr EmailSafe="true">` for emails so bidirectional reordering does not flip punctuation or signs.
- Keep `PrintDocumentLayout` CSS parameters (`CustomCss`, `CustomPageSize`, `Margin`, `FontFamily`) and `EmailLayoutTheme` tokens strictly to trusted developer-authored values; never pass untrusted user input into CSS parameters or `MarkupString`. Built-in guards reject `</style` breakouts, CSS declaration injection characters (`;`, `{`, `}`, `(`, `)`, `url(`, `expression(`), invalid `Dir`/`Align` values, non-positive pixel widths/sizes, and unsafe `EmailButton.Href` schemes (allowing only `http`, `https`, `mailto`, `tel`, and `#` fragments).
- Keep `Headless.HtmlRendering` decoupled from `Headless.Emails`: render the HTML body with `IHtmlRenderer`, render `Subject` and plain-text `MessageText` from `Headless.Generator.Resources`, and pass both to `SendSingleEmailRequest`.

---

## Core Concepts

### Culture resolution and isolation

Each `RenderAsync` call applies `HtmlRenderOptions` inside the per-render dispatcher scope and restores the caller's ambient `CultureInfo.CurrentCulture` and `CultureInfo.CurrentUICulture` on completion or failure:

| `HtmlRenderOptions.Culture` | `HtmlRenderOptions.UiCulture` | Effective formatting culture | Effective UI culture (`lang`, `dir`, catalogs) |
| --- | --- | --- | --- |
| `null` | `null` | `RazorHtmlRenderingOptions.DefaultCulture` if set, else ambient `CurrentCulture` | `RazorHtmlRenderingOptions.DefaultCulture` if set, else ambient `CurrentUICulture` |
| Set (e.g. `ar-EG`) | `null` | `ar-EG` | `ar-EG` |
| `null` | Set (e.g. `ar-EG`) | `DefaultCulture` if set, else ambient `CurrentCulture` | `ar-EG` |
| Set (e.g. `en-US`) | Set (e.g. `ar-EG`) | `en-US` (Western digits/dates) | `ar-EG` (Arabic strings and RTL layout) |

Every rendered component receives an immutable cascaded `HtmlRenderContext` (`Culture`, `UiCulture`, `Language`, `Direction`, `IsRightToLeft`, `CancellationToken`). Components inheriting `HtmlComponentBase` or `HtmlTemplateBase<TModel>` expose these directly as protected properties.

### Composing with `Headless.Emails`

`Headless.HtmlRendering` has no dependency on `Headless.Emails`. Render the HTML body in the recipient's culture, build the subject and plain-text fallback from your resource catalog in the same culture, and send through `IEmailSender` ([Email](emails.md)):

```csharp no-compile
var culture = CultureInfo.GetCultureInfo(recipient.Locale);
var html = await htmlRenderer.RenderAsync<WelcomeEmail, WelcomeEmailModel>(
    model,
    HtmlRenderOptions.ForCulture(culture),
    cancellationToken
);

var response = await emailSender.SendAsync(
    new SendSingleEmailRequest
    {
        From = "noreply@example.com",
        Destination = new EmailRequestDestination { ToAddresses = [recipient.Email] },
        Subject = AccountText.WelcomeSubject(uiCulture: culture),
        MessageHtml = html,
        MessageText = AccountText.WelcomePlainBody(model.RecipientName, uiCulture: culture),
    },
    cancellationToken
);
```

---

## Headless.HtmlRendering.Abstractions

Contracts and base component classes for authoring typed Razor HTML templates without taking a dependency on `Microsoft.AspNetCore.Components.Web`.

### Setup

```bash
dotnet add package Headless.HtmlRendering.Abstractions
```

Author an abstractions-only typed template in a `Headless.NET.Sdk.Razor` project (no dependency on `Headless.HtmlRendering.Razor`):

```razor
@inherits HtmlTemplateBase<InvoiceModel>

<!DOCTYPE html>
<html lang="@Language" dir="@Direction">
<head>
    <meta charset="utf-8" />
    <title>@Model.Title</title>
</head>
<body>
    <h1>@Model.Title</h1>
    <p>@Model.CustomerName — @Model.Total.ToString("N2", Culture)</p>
</body>
</html>
```

Render it from application code:

```csharp no-compile
var html = await htmlRenderer.RenderAsync<InvoiceDocument, InvoiceModel>(
    model,
    HtmlRenderOptions.ForCulture("en-US", uiCulture: "ar-EG"),
    cancellationToken
);
```

**Verify:** the project compiles with zero missing-property errors and `htmlRenderer.RenderAsync<InvoiceDocument, InvoiceModel>(...)` returns `<html lang="ar-EG" dir="rtl">` with HTML-encoded model text.

### Design and runtime behavior

- `IHtmlRenderer` exposes one core method (`RenderAsync<TComponent>(IReadOnlyDictionary<string, object?>? parameters, HtmlRenderOptions? options, CancellationToken cancellationToken)`).
- `HtmlRendererExtensions` adds app-facing overloads: parameterless `RenderAsync<TComponent>(options?, ct?)`, typed `RenderAsync<TComponent, TModel>(model, options?, ct?)`, and dictionary overloads with defaulted options or token.
- `HtmlRenderOptions.ForCulture(string, string?)` and `ForCulture(CultureInfo, CultureInfo?)` construct culture options without manual `CultureInfo.GetCultureInfo` boilerplate.

---

## Headless.HtmlRendering

The composition-root setup entry point (`AddHeadlessHtmlRendering`) and `HeadlessHtmlRenderingSetupBuilder`.

### Setup

```bash
dotnet add package Headless.HtmlRendering
```

```csharp
builder.Services.AddHeadlessHtmlRendering(setup => setup.UseRazor());
```

**Verify:** calling `AddHeadlessHtmlRendering(_ => { })` or calling `AddHeadlessHtmlRendering` twice throws `InvalidOperationException` immediately and leaves `IServiceCollection` unchanged.

### Design and runtime behavior

- Registration enforces a single provider and a single `AddHeadlessHtmlRendering` call per `IServiceCollection`.
- Provider packages contribute their registrations through `IHtmlRenderingProviderOptionsExtension`.

---

## Headless.HtmlRendering.Razor

The ASP.NET Core `HtmlRenderer` provider plus RTL-aware print and email layouts and primitives.

### Setup

```bash
dotnet add package Headless.HtmlRendering.Razor
```

`UseRazor` exposes parameterless, `IConfiguration`, `Action<RazorHtmlRenderingOptions>`, and `Action<RazorHtmlRenderingOptions, IServiceProvider>` overloads:

```csharp
// Follow ambient culture (recommended for ASP.NET Core hosts and culture-propagating workers):
builder.Services.AddHeadlessHtmlRendering(setup => setup.UseRazor());

// Or bind from configuration (for example HtmlRendering:DefaultCulture):
builder.Services.AddHeadlessHtmlRendering(setup =>
    setup.UseRazor(builder.Configuration.GetSection("HtmlRendering"))
);
```

Author a printable document template with the built-in `PrintDocumentLayout` and `<Ltr>` components:

```razor
@inherits HtmlTemplateBase<InvoiceModel>

<PrintDocumentLayout Title="@Model.Title">
    <Header>
        <h1>@Model.Title</h1>
        <p>@Model.CustomerName — <Ltr Text="@Model.InvoiceNumber" /></p>
    </Header>
    <ChildContent>
        <table>
            <thead>
                <tr>
                    <th>@(IsRightToLeft ? "البند" : "Item")</th>
                    <th>@(IsRightToLeft ? "المبلغ" : "Amount")</th>
                </tr>
            </thead>
            <tbody>
                @foreach (var line in Model.Lines)
                {
                    <tr>
                        <td>@line.Description</td>
                        <td><Ltr>@line.Amount.ToString("N2", Culture)</Ltr></td>
                    </tr>
                }
            </tbody>
        </table>
    </ChildContent>
</PrintDocumentLayout>
```

**Verify:** start the host with `"HtmlRendering": { "DefaultCulture": "xx-INVALID" }` and confirm startup fails with `OptionsValidationException` citing `DefaultCulture`.

### Configuration

| Option | Default | Notes |
| --- | --- | --- |
| `HtmlEncoder` | `HtmlEncoder.Create(UnicodeRanges.All)` | Scoped per render without mutating the host container's global `HtmlEncoder`. Emits clean UTF-8 for Arabic and other scripts while encoding `<`, `>`, `&`, `"`, and `'`. |
| `DefaultCulture` | `null` | Optional fallback BCP-47 culture name validated at startup with FluentValidation. Leave `null` to follow the ambient culture. |

### Layouts and components

| Component | Purpose | Key parameters |
| --- | --- | --- |
| `HtmlDocumentLayout` | Minimal RTL/LTR HTML5 shell (`lang`, `dir`, charset, viewport). Omits `lang` for invariant culture. | `Title`, `Lang`, `Dir`, `HeadContent`, `ChildContent` |
| `PrintDocumentLayout` | Printable HTML5 document with `@page` sizing, repeating `<thead>`/`<tfoot>`, `break-inside: avoid` on rows and `.avoid-break`, `.page-break`, `.no-print`, and logical CSS alignment. | `Title`, `PageSize` (`A4`, `Letter`, `Legal`, `Thermal80mm`), `CustomPageSize`, `Orientation` (`Portrait`, `Landscape`), `Margin` (`"12mm"`), `FontFamily`, `CustomCss`, `Header`, `ChildContent`, `Footer`, `HeadContent` |
| `EmailDocumentLayout` | Email-client-safe table layout with inline styles, Outlook MSO fixed-width wrapper, hidden preheader, and explicit `dir` + physical `align`/`text-align` for RTL and LTR. | `Title`, `Preheader`, `Theme` (`EmailLayoutTheme`), `Header`, `ChildContent`, `Footer`, `HeadContent` |
| `Ltr` | Isolates LTR tokens (codes, phones, negative amounts, dates) inside RTL text. | `Text`, `ChildContent`, `EmailSafe` (`false` emits `<bdi dir="ltr">`, `true` emits inline-styled `<span dir="ltr">`) |
| `EmailButton` | Bulletproof inline-styled CTA link button in a presentation table cell. Inherits default `BackgroundColor` from `EmailLayoutTheme.AccentColor`. | `Href` (`http`, `https`, `mailto`, `tel`, or `#` fragment), `Text`, `ChildContent`, `BackgroundColor`, `TextColor`, `BorderRadiusPx`, `FontSizePx`, `VerticalMarginPx`, `Align` (`left`/`center`/`right`; defaults to `right` in RTL, `left` in LTR) |
| `EmailDivider` | Email-safe inline horizontal divider row. Inherits default `Color` from `EmailLayoutTheme.BorderColor`. | `Color`, `VerticalMarginPx` |

### Design and runtime behavior

- **No web host required.** Depends only on `Microsoft.AspNetCore.Components.Web`; never pulls `Microsoft.AspNetCore.App`, Kestrel, or MVC.
- **Per-render isolation.** `IHtmlRenderer` is registered as a singleton. Each `RenderAsync` opens and disposes its own `AsyncServiceScope` and `HtmlRenderer`, so concurrent renders in different cultures never contend or leak components, and scoped `@inject` services dispose when the render finishes.
- **Cancellation.** `cancellationToken.ThrowIfCancellationRequested()` is checked before rendering, inside the dispatcher callback, and after rendering completes, and the token is cascaded via `HtmlRenderContext.CancellationToken` for async `OnInitializedAsync` work.
- **Trimming and AOT.** `TComponent` preserves all members via `[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)]`. Upstream `Microsoft.AspNetCore.Components` emits one `IL2104` trim warning under `PublishTrimmed`/`PublishAot`, while rendered components execute cleanly.

---

## Headless.HtmlRendering.Testing

Standalone test renderer and HTML normalizer for unit and snapshot tests with zero test-framework coupling.

### Setup

```bash
dotnet add package Headless.HtmlRendering.Testing
```

```csharp no-compile
public sealed class InvoiceTemplateTests : Headless.Testing.Tests.TestBase
{
    [Fact]
    public async Task should_match_rtl_arabic_invoice_snapshot()
    {
        await using var renderer = new HtmlTestRenderer();

        var html = await renderer.RenderSnapshotAsync<InvoiceDocument, InvoiceModel>(
            model,
            HtmlRenderOptions.ForCulture("en-US", uiCulture: "ar-EG"),
            AbortToken
        );

        await Verify(html, extension: "html");
    }
}
```

**Verify:** run the test under `dotnet test` and confirm the rendered HTML snapshot matches cleanly across Linux, macOS, and Windows line endings.

### Design and runtime behavior

- `HtmlTestRenderer` implements `IHtmlRenderer`, builds an isolated `ServiceProvider` with `UseRazor()` and `NullLoggerFactory.Instance`, and accepts optional `configureServices` (for `@inject` stubs) and `configureOptions` delegates.
- `RenderSnapshotAsync` renders the component and passes the output through `HtmlSnapshotNormalizer.Normalize`, which normalizes CRLF/CR to LF, trims trailing spaces per line, and collapses extra blank lines.
- Dispose `HtmlTestRenderer` (`await using`) after the test to release its service provider.
