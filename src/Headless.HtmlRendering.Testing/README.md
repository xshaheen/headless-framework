# Headless.HtmlRendering.Testing

Standalone Razor HTML test renderer, cross-platform HTML snapshot normalizer, and offline email compatibility validator for unit and snapshot tests.

## Why use this package

Renders typed `.razor` components in unit and snapshot tests (such as Verify or AwesomeAssertions) with explicit culture and DI service overrides, and validates rendered email HTML against email-client limits and CSS/markup traps (`EmailCompatibilityValidator`), without booting an ASP.NET Core host or pulling any test-framework dependency.

## Install

```bash
dotnet add package Headless.HtmlRendering.Testing
```

## Documentation

- [Headless Framework](https://github.com/xshaheen/headless-framework#readme)
- [HTML Rendering guide](https://github.com/xshaheen/headless-framework/blob/main/docs/llms/html-rendering.md#headlesshtmlrenderingtesting)
