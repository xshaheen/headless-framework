# Headless.HtmlRendering.Abstractions

Defines the provider-agnostic contracts and base component classes for typed HTML rendering.

## Why use this package

Decouples application and domain templates from any specific HTML rendering host. Libraries that author typed Razor document or email templates and inject `IHtmlRenderer` reference this package alone, without pulling in `Microsoft.AspNetCore.Components.Web` or `Microsoft.AspNetCore.App`.

## Install

```bash
dotnet add package Headless.HtmlRendering.Abstractions
```

## Documentation

- [Headless Framework](https://github.com/xshaheen/headless-framework#readme)
- [HTML Rendering guide](https://github.com/xshaheen/headless-framework/blob/main/docs/llms/html-rendering.md#headlesshtmlrenderingabstractions)
