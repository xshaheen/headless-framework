---
domain: HTML Rendering
packages: HtmlRendering.Abstractions, HtmlRendering, HtmlRendering.Testing
---

# HTML Rendering

> Typed, HTML-encoded, culture-aware HTML rendering for printable documents and branded email layouts using Razor components with no web host required.

## Orientation

Install `Headless.HtmlRendering.Abstractions` in projects that only inject `IHtmlRenderer`, derive plain-text email bodies (`HtmlPlainText`, `RenderEmailAsync`), or author custom templates on `HtmlTemplateBase<TModel>` / `HtmlComponentBase` without the built-in layouts. Install `Headless.HtmlRendering` at the composition root and in template libraries that use the built-in print or email layouts (`PrintDocumentLayout`, `EmailDocumentLayout`, `HtmlDocumentLayout`, `Ltr`, `EmailFont`, `EmailButton`, `EmailDivider`, `EmailSection`, `EmailRow`, `EmailColumn`, `EmailHeading`, `EmailText`, `EmailLink`, `EmailImage`, `EmailKeyValueList`, `EmailKeyValueRow`, `EmailCodeBlock`, `EmailCodeInline`). Install `Headless.HtmlRendering.Testing` in unit and snapshot test projects.

| Need | Package | Entry point |
| --- | --- | --- |
| Template contracts, `IHtmlRenderer`, and plain-text derivation | `Headless.HtmlRendering.Abstractions` | `IHtmlRenderer`, `IHtmlTemplate<TModel>`, `HtmlTemplateBase<TModel>`, `HtmlComponentBase`, `HtmlRenderOptions`, `HtmlRenderContext`, `HtmlPlainText`, `HtmlPlainTextOptions`, `RenderedEmail` |
| Razor renderer, DI setup, RTL print & email layouts and primitives | `Headless.HtmlRendering` | `AddHeadlessHtmlRendering(...)`, `HtmlRenderingOptions`, `HtmlDocumentLayout`, `PrintDocumentLayout`, `EmailDocumentLayout`, `Ltr`, `EmailFont`, `EmailSection`, `EmailRow`, `EmailColumn`, `EmailHeading`, `EmailText`, `EmailLink`, `EmailImage`, `EmailKeyValueList`, `EmailKeyValueRow`, `EmailCodeBlock`, `EmailCodeInline`, `EmailButton`, `EmailDivider` |
| Standalone unit, snapshot, and email compatibility tests | `Headless.HtmlRendering.Testing` | `HtmlTestRenderer`, `HtmlSnapshotNormalizer`, `EmailCompatibilityValidator`, `EmailCompatibilityOptions`, `EmailCompatibilityReport`, `EmailCompatibilityException` |
| Development-only browser preview (HTML, plain text, Desktop/Phone, RTL/LTR) | `Headless.DevInbox.Dashboard` | `AddDevInboxTemplates(...)` ([Dev inbox module](dashboards/dev-inbox-module.md#razor-template-previews)) |

Use `Headless.NET.Sdk.Razor` for projects that contain `.razor` templates. Short localized text (email subjects, SMS, push notifications) stays in `Headless.Resources.Generator` catalogs ([Utilities](utilities.md#headlessresourcesgenerator)).

```csharp
builder.Services.AddHeadlessHtmlRendering();
```

**Verify:** start the host with `"HtmlRendering": { "DefaultCulture": "xx-INVALID" }` bound to `AddHeadlessHtmlRendering(builder.Configuration.GetSection("HtmlRendering"))` and confirm startup fails with `OptionsValidationException`. Render one template in a test with `HtmlTestRenderer` and assert `<html lang="..." dir="...">` and HTML-encoded dynamic text.

## Agent Rules

- Register `IHtmlRenderer` directly on `IServiceCollection` with `AddHeadlessHtmlRendering(...)`. Calling it more than once is idempotent (`TryAddSingleton`) and layers option delegates.
- Inherit typed templates from `HtmlTemplateBase<TModel>` and render them with `renderer.RenderAsync<TTemplate, TModel>(model, options, cancellationToken)` so model types and template properties are checked at compile time. Use the dictionary overload only when a component declares multiple independent `[Parameter]` properties.
- Pass an explicit `HtmlRenderOptions` (`HtmlRenderOptions.ForCulture("ar-EG")`, or `HtmlRenderOptions.ForCulture("en-US", uiCulture: "ar-EG")`) when rendering for a specific recipient or document language in a background worker, job, or message consumer. Never rely on the worker's ambient culture for recipient-facing output.
- Do not inject `Microsoft.AspNetCore.Components.Web.HtmlRenderer` directly or register it as a singleton. `HtmlRenderer` retains every rendered component until disposed and serializes calls through a single dispatcher; `IHtmlRenderer` opens and disposes an `AsyncServiceScope` and `HtmlRenderer` per render.
- Do not override `HtmlRenderingOptions.HtmlEncoder` with `HtmlEncoder.Default` when rendering Arabic or other non-ASCII scripts unless you specifically want numeric `&#x...;` entities. The default encoder uses `UnicodeRanges.All`, which outputs clean UTF-8 while still HTML-encoding `<`, `>`, `&`, `"`, and `'`.
- Wrap LTR tokens inside Arabic RTL prose (invoice numbers, phone numbers, negative amounts, dates, URLs) in `<Ltr>` for print documents or `<Ltr EmailSafe="true">` for emails so bidirectional reordering does not flip punctuation or signs.
- Keep `PrintDocumentLayout` CSS parameters (`CustomCss`, `CustomPageSize`, `Margin`, `FontFamily`), `EmailFont` parameters, and `EmailLayoutTheme` tokens strictly to trusted developer-authored values; never pass untrusted user input into CSS parameters or `MarkupString`. Built-in guards reject `</style` breakouts, CSS declaration injection characters and constructs (`;`, `{`, `}`, `(`, `)`, `\`, `/*`, `*/`, ASCII control characters, unbalanced quotes, `url(`, `expression(`), invalid `Dir`/`Align`/`VerticalAlign`/`Target`/`Style`/`WebFontFormat`/`FontStyle` values, out-of-range `Level`/`FontWeight`/`LineHeight`/pixel sizes, ASCII control characters anywhere in `Href`/`Src`/`WebFontUrl` (including leading or trailing `\r`, `\n`, or `\t`), unsafe `Href` schemes (`EmailButton`, `EmailLink`, `EmailImage.Href`: only `http`, `https`, `mailto`, `tel`, and `#` fragments), unsafe `EmailFont.WebFontUrl` schemes (only `https` and `http`), and unsafe `EmailImage.Src` schemes (only `https`, `http`, `cid`, and non-SVG `data:image/` URIs).
- `Dir` overrides on `EmailDocumentLayout`, `EmailSection`, `EmailRow`, `EmailColumn`, and `EmailKeyValueList` cascade to nested email primitives, so an `<EmailSection Dir="ltr">` inside an RTL email renders its child headings, paragraphs, buttons, and key-value rows left-to-right. To set the whole email's culture and formatting, pass `HtmlRenderOptions.ForCulture(...)`.
- Keep `Headless.HtmlRendering` decoupled from `Headless.Emails`: render the HTML and plain-text bodies together with `renderer.RenderEmailAsync<TTemplate, TModel>(...)` (or derive plain text separately via `HtmlPlainText.Convert(html)`), render `Subject` from `Headless.Resources.Generator`, and pass them to `SendSingleEmailRequest`.
- Mark decorative or email-only HTML blocks that should not appear in plain-text fallbacks with `data-skip-in-text="true"`. `EmailDocumentLayout`'s hidden `Preheader` emits this attribute automatically.

---

## Core Concepts

### Culture resolution and isolation

Each `RenderAsync` call applies `HtmlRenderOptions` inside the per-render dispatcher scope and restores the caller's ambient `CultureInfo.CurrentCulture` and `CultureInfo.CurrentUICulture` on completion or failure:

| `HtmlRenderOptions.Culture` | `HtmlRenderOptions.UiCulture` | Effective formatting culture | Effective UI culture (`lang`, `dir`, catalogs) |
| --- | --- | --- | --- |
| `null` | `null` | `HtmlRenderingOptions.DefaultCulture` if set, else ambient `CurrentCulture` | `HtmlRenderingOptions.DefaultCulture` if set, else ambient `CurrentUICulture` |
| Set (e.g. `ar-EG`) | `null` | `ar-EG` | `ar-EG` |
| `null` | Set (e.g. `ar-EG`) | `DefaultCulture` if set, else ambient `CurrentCulture` | `ar-EG` |
| Set (e.g. `en-US`) | Set (e.g. `ar-EG`) | `en-US` (Western digits/dates) | `ar-EG` (Arabic strings and RTL layout) |

Every rendered component receives an immutable cascaded `HtmlRenderContext` (`Culture`, `UiCulture`, `Language`, `Direction`, `IsRightToLeft`, `CancellationToken`). Components inheriting `HtmlComponentBase` or `HtmlTemplateBase<TModel>` expose these directly as protected properties.

### Composing with `Headless.Emails`

`Headless.HtmlRendering` has no dependency on `Headless.Emails`. Render both the HTML body and its derived plain-text fallback in one call via `RenderEmailAsync` in the recipient's culture, build `Subject` from your resource catalog in the same culture, and send through `IEmailSender` ([Email](emails.md)):

```csharp no-compile
var culture = CultureInfo.GetCultureInfo(recipient.Locale);
var email = await htmlRenderer.RenderEmailAsync<WelcomeEmail, WelcomeEmailModel>(
    model,
    HtmlRenderOptions.ForCulture(culture),
    cancellationToken: cancellationToken
);

var response = await emailSender.SendAsync(
    new SendSingleEmailRequest
    {
        From = "noreply@example.com",
        Destination = new EmailRequestDestination { ToAddresses = [recipient.Email] },
        Subject = AccountText.WelcomeSubject(uiCulture: culture),
        MessageHtml = email.Html,
        MessageText = email.PlainText,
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

Author an abstractions-only typed template in a `Headless.NET.Sdk.Razor` project (no dependency on `Headless.HtmlRendering`):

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
- `HtmlRendererExtensions` adds app-facing `RenderAsync` and `RenderEmailAsync` overloads (parameterless, typed `IHtmlTemplate<TModel>`, and dictionary parameters). `RenderEmailAsync` returns `RenderedEmail` (`Html` and `PlainText`).
- `HtmlPlainText.Convert(html, options?)` derives clean `text/plain` content using a zero-dependency, pure-managed HTML walker: it strips `<head>`, `<style>`, `<script>`, `<title>`, `<svg>`, HTML/MSO comments, `[data-skip-in-text="true"]`, `[hidden]` elements (except `hidden="until-found"`), and hidden preheaders (`display:none` / `mso-hide:all`); formats links as `Label (url)` while omitting redundant URLs and `#` fragments; preserves headings, paragraphs, lists (`ul`/`ol`), blockquotes, `<pre>` blocks, and RTL/LTR Unicode text; and separates table cells without gluing text together.
- `HtmlRenderOptions.ForCulture(string, string?)` and `ForCulture(CultureInfo, CultureInfo?)` construct culture options without manual `CultureInfo.GetCultureInfo` boilerplate.

---

## Headless.HtmlRendering

The ASP.NET Core `HtmlRenderer` implementation, `AddHeadlessHtmlRendering` registration overloads, and RTL-aware print and email layouts and primitives.

### Setup

```bash
dotnet add package Headless.HtmlRendering
```

`AddHeadlessHtmlRendering` exposes parameterless, `IConfiguration`, `Action<HtmlRenderingOptions>`, and `Action<HtmlRenderingOptions, IServiceProvider>` overloads:

```csharp
// Follow ambient culture (recommended for ASP.NET Core hosts and culture-propagating workers):
builder.Services.AddHeadlessHtmlRendering();

// Or bind from configuration (for example HtmlRendering:DefaultCulture):
builder.Services.AddHeadlessHtmlRendering(builder.Configuration.GetSection("HtmlRendering"));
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
| `EmailDocumentLayout` | Email-client-safe table layout with inline styles, Outlook MSO fixed-width wrapper, hidden preheader (`data-skip-in-text="true"`), and explicit `dir` + physical `align`/`text-align` for RTL and LTR. | `Title`, `Preheader`, `Theme` (`EmailLayoutTheme`), `Lang`, `Dir`, `Header`, `ChildContent`, `Footer`, `HeadContent` |
| `Ltr` | Isolates LTR tokens (codes, phones, negative amounts, dates) inside RTL text. | `Text`, `ChildContent`, `EmailSafe` (`false` emits `<bdi dir="ltr">`, `true` emits inline-styled `<span dir="ltr">`) |
| `EmailFont` | `@font-face` declaration with Outlook `mso-font-alt` fallback for placement inside `EmailDocumentLayout.HeadContent`. | `FontFamily`, `FallbackFontFamily`, `MsoFallbackFont`, `WebFontUrl`, `WebFontFormat` (`woff2`/`woff`/`truetype`/`opentype`/`embedded-opentype`/`svg`), `FontWeight`, `FontStyle`, `ApplyGlobally` |
| `EmailSection` | Presentation table container with outer background/border/margin on `<table>` and inner padding/alignment on `<td>` for Outlook compatibility; cascades `Dir` to children. | `ChildContent`, `BackgroundColor`, `BorderColor`, `BorderRadiusPx`, `PaddingPx`, `PaddingVerticalPx`, `PaddingHorizontalPx`, `VerticalMarginPx`, `MarginTopPx`, `MarginBottomPx`, `Align`, `Dir` |
| `EmailRow` | Horizontal presentation table row hosting `EmailColumn` cells; cascades `Dir` to children. | `ChildContent`, `VerticalMarginPx`, `MarginTopPx`, `MarginBottomPx`, `Dir` |
| `EmailColumn` | Table cell inside `EmailRow` with RTL/LTR physical alignment, vertical alignment, and optional background; cascades `Dir` to children. | `ChildContent`, `Width`, `BackgroundColor`, `Align`, `VerticalAlign` (`top`/`middle`/`bottom`), `PaddingPx`, `PaddingVerticalPx`, `PaddingHorizontalPx`, `Dir` |
| `EmailHeading` | Semantic heading (`<h1>`–`<h6>`) with inline typography and cascaded `EmailLayoutTheme` colors/font stack. | `Level` (`1`–`6`), `Text`, `ChildContent`, `Color`, `FontSizePx`, `FontWeight`, `MarginTopPx`, `MarginBottomPx`, `Align`, `Dir` |
| `EmailText` | Styled email paragraph (`<p>`) with cascaded `EmailLayoutTheme` primary or muted text color. | `Text`, `ChildContent`, `Muted`, `Color`, `FontSizePx`, `FontWeight`, `LineHeight`, `MarginTopPx`, `MarginBottomPx`, `Align`, `Dir` |
| `EmailLink` | Inline hyperlink with validated `Href` scheme and cascaded `EmailLayoutTheme.AccentColor`. | `Href` (`http`, `https`, `mailto`, `tel`, or `#` fragment), `Text`, `ChildContent`, `Color`, `Underline`, `FontWeight`, `Target` |
| `EmailImage` | Outlook-safe image with required `Alt` (empty `""` allowed for decorative images), validated `Src`, and optional clickable `Href`. | `Src` (`https`, `http`, `cid`, or non-SVG `data:image/`), `Alt`, `Href`, `WidthPx`, `HeightPx`, `BorderRadiusPx`, `VerticalMarginPx`, `Align` |
| `EmailKeyValueList` | Bordered presentation table container for structured transactional summaries (compose with `EmailKeyValueRow`); cascades `Dir` to children. | `ChildContent`, `BackgroundColor`, `BorderColor`, `BorderRadiusPx`, `VerticalMarginPx`, `Dir` |
| `EmailKeyValueRow` | Label/value summary row inside `EmailKeyValueList` with automatic RTL/LTR start/end alignment. | `Label`, `Value`, `ChildContent`, `Emphasize`, `ShowDivider`, `ValueLtr`, `LabelWidth`, `Dir` |
| `EmailCodeBlock` | Monospace OTP / verification code callout that always isolates the code payload as `dir="ltr"` using `EmailLayoutTheme.MonospaceFontFamily`. | `Code`, `ChildContent`, `Label`, `LetterSpacingPx`, `FontSizePx`, `BackgroundColor`, `BorderColor`, `TextColor`, `BorderRadiusPx`, `VerticalMarginPx`, `Align`, `Dir` |
| `EmailCodeInline` | Inline monospace `<code>` pill for identifiers, invoice numbers, or commands inside prose; isolates `dir="ltr"` by default. | `Text`, `ChildContent`, `BackgroundColor`, `TextColor`, `BorderColor`, `FontSizePx`, `BorderRadiusPx`, `IsolateLtr` |
| `EmailButton` | Bulletproof inline-styled CTA link button with Outlook MSO padding guards (`mso-font-width` / `mso-text-raise`). Inherits defaults from `EmailLayoutTheme` (`AccentColor`, `AccentTextColor`, `FontFamily`). | `Href`, `Text`, `ChildContent`, `BackgroundColor`, `TextColor`, `BorderColor`, `PaddingVerticalPx`, `PaddingHorizontalPx`, `FullWidth`, `BorderRadiusPx`, `FontSizePx`, `VerticalMarginPx`, `MarginTopPx`, `MarginBottomPx`, `Align`, `Dir` |
| `EmailDivider` | Email-safe inline horizontal divider row. Inherits default `Color` from `EmailLayoutTheme.BorderColor`. | `Color`, `ThicknessPx`, `Style` (`solid`/`dashed`/`dotted`), `VerticalMarginPx` |

### Design and runtime behavior

- **No web host required.** Depends only on `Microsoft.AspNetCore.Components.Web`; never pulls `Microsoft.AspNetCore.App`, Kestrel, or MVC.
- **Per-render isolation.** `IHtmlRenderer` is registered as a singleton. Each `RenderAsync` opens and disposes its own `AsyncServiceScope` and `HtmlRenderer`, so concurrent renders in different cultures never contend or leak components, and scoped `@inject` services dispose when the render finishes.
- **Cancellation.** `cancellationToken.ThrowIfCancellationRequested()` is checked before rendering, inside the dispatcher callback, and after rendering completes, and the token is cascaded via `HtmlRenderContext.CancellationToken` for async `OnInitializedAsync` work.
- **Trimming and AOT.** `TComponent` preserves all members via `[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)]`. Upstream `Microsoft.AspNetCore.Components` emits one `IL2104` trim warning under `PublishTrimmed`/`PublishAot`, while rendered components execute cleanly.

---

## Headless.HtmlRendering.Testing

Standalone test renderer, HTML normalizer, and offline email compatibility validator for unit and snapshot tests with zero test-framework coupling.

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

    [Fact]
    public async Task should_pass_email_client_compatibility_checks()
    {
        await using var renderer = new HtmlTestRenderer();

        var email = await renderer.RenderEmailAsync<ReceiptEmail, ReceiptModel>(
            receipt,
            HtmlRenderOptions.ForCulture("en-US", uiCulture: "ar-EG"),
            cancellationToken: AbortToken
        );

        EmailCompatibilityValidator.AssertCompatible(email.Html, failOnWarnings: true);
    }
}
```

**Verify:** run the test under `dotnet test` and confirm the rendered HTML snapshot matches cleanly across Linux, macOS, and Windows line endings and `EmailCompatibilityValidator.AssertCompatible(...)` passes with zero errors and warnings.

### Design and runtime behavior

- `HtmlTestRenderer` implements `IHtmlRenderer`, builds an isolated `ServiceProvider` with `AddHeadlessHtmlRendering()` and `NullLoggerFactory.Instance`, and accepts optional `configureServices` (for `@inject` stubs) and `configureOptions` delegates.
- `RenderSnapshotAsync` renders the component and passes the output through `HtmlSnapshotNormalizer.Normalize`, which normalizes CRLF/CR to LF everywhere while trimming trailing spaces and collapsing extra blank lines outside `<pre>`, `<textarea>`, and multiline quoted attributes.
- `EmailCompatibilityValidator.Validate(html, options?)` returns an `EmailCompatibilityReport` (`HtmlByteCount`, `Issues`, `Errors`, `Warnings`, `IsCompatible`, `HasWarnings`, `AssertCompatible(failOnWarnings)`), and `EmailCompatibilityValidator.AssertCompatible(html, options?, failOnWarnings?)` validates and throws `EmailCompatibilityException` on failure. Rules cover Gmail's 102 KB clip limit (`EMAIL001`/`EMAIL002`), unsupported elements (`EMAIL003`), inline `<svg>` (`EMAIL004`), unsafe URLs and `data:image/svg` URIs (`EMAIL005`), insecure `http://` URLs (`EMAIL006`), missing `<img alt>` (`EMAIL007`), non-SVG `data:`/`.svg` images (`EMAIL008`), unsupported layout CSS (`display: flex/grid`, `position: fixed/sticky/absolute/relative`, `EMAIL009`), CSS custom properties (`--*` / `var(...)`, `EMAIL010`), Outlook-dropped color functions (`hsl`/`hsla`/`oklch`/`oklab`, `EMAIL011`), missing `<html>` `dir`/`lang` (`EMAIL012`/`EMAIL013`), and external `<link rel="stylesheet">` (`EMAIL014`). Note that `EmailImage` allows non-SVG `data:image/` URIs for inline assets while `EmailCompatibilityValidator` flags `data:` images with `EMAIL008` warnings because Gmail strips them; suppress individual rule codes per test via `EmailCompatibilityOptions.IgnoredCodes` when intentional.
- Dispose `HtmlTestRenderer` (`await using`) after the test to release its service provider.
