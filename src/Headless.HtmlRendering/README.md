# Headless.HtmlRendering

ASP.NET Core Razor `HtmlRenderer` implementation, DI registration (`AddHeadlessHtmlRendering`), RTL-aware print and email layouts, and bidi/email components.

## Why use this package

Renders typed `.razor` documents and branded email layouts with no web host (`Microsoft.AspNetCore.App` is not required). Ships `PrintDocumentLayout`, `EmailDocumentLayout`, `HtmlDocumentLayout`, `<Ltr>`, `<EmailFont>`, `<EmailSection>`, `<EmailRow>`, `<EmailColumn>`, `<EmailHeading>`, `<EmailText>`, `<EmailLink>`, `<EmailImage>`, `<EmailKeyValueList>`, `<EmailKeyValueRow>`, `<EmailCodeBlock>`, `<EmailCodeInline>`, `<EmailButton>`, and `<EmailDivider>` with per-render culture isolation and clean UTF-8 Arabic encoding by default.

## Install

```bash
dotnet add package Headless.HtmlRendering
```

## Documentation

- [Headless Framework](https://github.com/xshaheen/headless-framework#readme)
- [HTML Rendering guide](https://github.com/xshaheen/headless-framework/blob/main/docs/llms/html-rendering.md#headlesshtmlrendering)
