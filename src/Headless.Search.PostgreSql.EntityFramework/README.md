# Headless.Search.PostgreSql.EntityFramework

Maps Arabic search keys into an EF Core model on PostgreSQL.

## Why use this package

Adds language-agnostic PostgreSQL `pg_trgm` index, matching, and word-similarity ranking helpers (`HasTrigramIndex`, `WhereTrigramMatches`, `OrderByTrigramRank`) alongside stored, trigram-indexed Arabic search keys, query normalization, ranking, and version-upgrade migration helpers.

## Install

```bash
dotnet add package Headless.Search.PostgreSql.EntityFramework
```

## Documentation

- [Headless Framework](https://github.com/xshaheen/headless-framework#readme)
- [Search guide](https://github.com/xshaheen/headless-framework/blob/main/docs/llms/search.md#headlesssearchpostgresqlentityframework)
