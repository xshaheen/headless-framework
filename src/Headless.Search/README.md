# Headless.Search

Defines script-agnostic character-folding rule sets (`SearchRuleSet`, `SearchRuleSetBuilder`), the built-in versioned Arabic (+ Latin) preset (`ArabicSearchRuleSet`, `ArabicSearchNormalizer`), `SearchMatchMode`, and `AddHeadlessSearch`.

## Why use this package

Provides a single deterministic rule table that compiles to both a fast C# normalizer (for in-memory filtering and for locating matches in the original text to highlight them) and database normalization functions without binding to a database.

## Install

```bash
dotnet add package Headless.Search
```

## Documentation

- [Headless Framework](https://github.com/xshaheen/headless-framework#readme)
- [Search guide](https://github.com/xshaheen/headless-framework/blob/main/docs/llms/search.md#headlesssearch)
