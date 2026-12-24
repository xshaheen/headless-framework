# Headless.Search.PostgreSql.EntityFramework

Maps PostgreSQL `pg_trgm` trigram indexes and normalized search keys into an EF Core model.

## Why use this package

Adds language-agnostic PostgreSQL `pg_trgm` index, matching, and word-similarity ranking helpers (`HasTrigramIndex`, `WhereTrigramMatches`, `OrderByTrigramRank`), generic normalized-key helpers for any immutable SQL function (`HasNormalizedSearchKey`, `WhereNormalizedSearchMatches`, `OrderByNormalizedSearchRank`, `SetNormalizedSearchKeyExpression`), and the built-in Arabic search key helpers.

## Install

```bash
dotnet add package Headless.Search.PostgreSql.EntityFramework
```

## Documentation

- [Headless Framework](https://github.com/xshaheen/headless-framework#readme)
- [Search guide](https://github.com/xshaheen/headless-framework/blob/main/docs/llms/search.md#headlesssearchpostgresqlentityframework)
