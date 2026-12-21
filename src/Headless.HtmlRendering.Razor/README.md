# Headless.HtmlRendering.Razor

ASP.NET Core Razor `HtmlRenderer` provider, RTL-aware print and email document layouts, and bidi/email components for Headless Framework.

## Why use this package

Renders compile-time-checked `.razor` documents and transactional emails to HTML strings in web hosts and background workers alike, without requiring `Microsoft.AspNetCore.App`. Handles per-render culture scoping, clean UTF-8 Arabic output without numeric entity bloat, print CSS `@page` layouts, and email-client-safe RTL/LTR tables.

## Install

```bash
dotnet add package Headless.HtmlRendering.Razor
```

## Documentation

- [Headless Framework](https://github.com/xshaheen/headless-framework#readme)
- [HTML Rendering guide](https://github.com/xshaheen/headless-framework/blob/main/docs/llms/html-rendering.md#headlesshtmlrenderingrazor)
